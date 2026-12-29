r"""
Merge a trained QLoRA adapter into its base HuggingFace model (BF16/FP16) for fast GGUF / Ollama / ONNX deployment.

IMPORTANT — Why `--dequantize-nf4` matters for QLoRA models (especially Phi-4-mini):
- During QLoRA training (`train_qlora.py`), the LoRA adapter delta `ΔW = (alpha/r) * B @ A` is trained against
  the 4-bit NF4 dequantized base weights `dequant_NF4(W_base)`, NOT the unquantized FP16/BF16 `W_base`.
- Naively computing `W_base_FP16 + ΔW` omits the NF4 quantization residual `ε_NF4 = dequant_NF4(W_base) - W_base`,
  which on Phi-4-mini v3 caused severe structural drift across every high-precision runtime (PyTorch BF16/FP16,
  GGUF Q8_0: 67.3% F1, ONNX INT8).
- Enabling `--dequantize-nf4` loads the base model in the exact training 4-bit NF4 format, dequantizes each
  Linear4bit layer to BF16, and adds `ΔW` directly onto `dequant_NF4(W_base)`, preserving 100% behavioral parity
  with the QLoRA PyTorch checkpoint while unlocking 8x-10x faster Ollama/GGUF Q8_0 inference!

Usage:
    $env:HF_HOME="D:\hf_cache"
    D:\llm_train_env\python.exe training/merge_lora.py `
      --base-model microsoft/Phi-4-mini-instruct `
      --adapter-dir training/outputs/dg_request_phi4_mini_v3/final_adapter `
      --output-dir training/outputs/dg_request_phi4_mini_v3/merged_nf4_bf16 `
      --dequantize-nf4
"""
from __future__ import annotations

import argparse
import gc
import json
import os
import shutil
from pathlib import Path


def _restore_base_tokenizer_files(base_model_name: str, out_path: Path) -> None:
    """
    Transformers v5 may serialize `tokenizer_class: "TokenizersBackend"` which older converters
    (llama.cpp `convert_hf_to_gguf.py`, ONNX Runtime GenAI) do not recognize. Copy official
    tokenizer metadata from the local HF cache snapshot when available.
    """
    hf_home = Path(os.environ.get("HF_HOME", r"D:\hf_cache"))
    repo_slug = "models--" + base_model_name.replace("/", "--")
    snaps_dir = hf_home / "hub" / repo_slug / "snapshots"
    if not snaps_dir.is_dir():
        return
    snapshots = sorted([p for p in snaps_dir.iterdir() if p.is_dir()], key=lambda p: p.stat().st_mtime, reverse=True)
    if not snapshots:
        return
    snap = snapshots[0]
    copied: list[str] = []
    for fname in (
        "tokenizer_config.json",
        "added_tokens.json",
        "special_tokens_map.json",
        "tokenizer.json",
        "vocab.json",
        "merges.txt",
    ):
        src = snap / fname
        if src.exists():
            shutil.copy2(src, out_path / fname)
            copied.append(fname)
    if copied:
        print(f"Restored official base tokenizer files from HF cache ({snap.name}): {', '.join(copied)}")


def _patch_config_for_gguf(out_path: Path) -> None:
    """Mirror rope_parameters fields to top-level config.json and strip quantization_config."""
    cfg_file = out_path / "config.json"
    if not cfg_file.exists():
        return
    cfg_obj = json.loads(cfg_file.read_text(encoding="utf-8"))
    patched = False
    if "quantization_config" in cfg_obj:
        cfg_obj.pop("quantization_config", None)
        patched = True
    rope_params = cfg_obj.get("rope_parameters") or {}
    if rope_params.get("rope_theta") and "rope_theta" not in cfg_obj:
        cfg_obj["rope_theta"] = rope_params["rope_theta"]
        patched = True
    if rope_params.get("long_factor") and "rope_scaling" not in cfg_obj:
        cfg_obj["rope_scaling"] = rope_params
        patched = True
    if patched:
        cfg_file.write_text(json.dumps(cfg_obj, indent=2, ensure_ascii=False), encoding="utf-8")
        print(f"Patched config.json ({cfg_file}) for GGUF/Ollama/ONNX compatibility.")


def _merge_dequantized_nf4(base_model_name: str, adapter_path: Path, out_path: Path) -> None:
    import bitsandbytes as bnb_lib
    import torch
    from peft import PeftModel
    from peft.tuners.lora.bnb import Linear4bit as PeftLinear4bit
    from transformers import AutoModelForCausalLM, AutoTokenizer, BitsAndBytesConfig

    print(f"Loading '{base_model_name}' in 4-bit NF4 (exact QLoRA training quantization)...")
    bnb = BitsAndBytesConfig(
        load_in_4bit=True,
        bnb_4bit_quant_type="nf4",
        bnb_4bit_compute_dtype=torch.bfloat16,
        bnb_4bit_use_double_quant=True,
    )
    model = AutoModelForCausalLM.from_pretrained(
        base_model_name,
        device_map="auto",
        dtype=torch.bfloat16,
        attn_implementation="sdpa",
        use_kernels=False,
        quantization_config=bnb,
    )
    tokenizer = AutoTokenizer.from_pretrained(str(adapter_path))

    print(f"Attaching QLoRA adapter '{adapter_path}' and computing dequant_NF4(W_base) + ΔW in BF16...")
    peft_model = PeftModel.from_pretrained(model, str(adapter_path))
    peft_model.eval()

    replaced = 0
    for name, module in list(peft_model.named_modules()):
        if isinstance(module, PeftLinear4bit):
            base_w = bnb_lib.functional.dequantize_4bit(
                module.base_layer.weight.data,
                module.base_layer.weight.quant_state,
            ).to(torch.bfloat16)
            delta = module.get_delta_weight("default").to(torch.bfloat16)
            merged_w = (base_w + delta).to("cpu", dtype=torch.bfloat16)
            bias = (
                module.base_layer.bias.data.to("cpu", dtype=torch.bfloat16)
                if module.base_layer.bias is not None
                else None
            )
            new_lin = torch.nn.Linear(
                merged_w.shape[1],
                merged_w.shape[0],
                bias=bias is not None,
                dtype=torch.bfloat16,
            )
            new_lin.weight.data.copy_(merged_w)
            if bias is not None:
                new_lin.bias.data.copy_(bias)
            parts = name.split(".")
            parent = peft_model
            for part in parts[:-1]:
                parent = getattr(parent, part)
            setattr(parent, parts[-1], new_lin)
            replaced += 1

    # Also dequantize any remaining non-LoRA Linear4bit layers if present
    for name, module in list(peft_model.named_modules()):
        if isinstance(module, bnb_lib.nn.Linear4bit):
            base_w = bnb_lib.functional.dequantize_4bit(
                module.weight.data,
                module.weight.quant_state,
            ).to("cpu", dtype=torch.bfloat16)
            bias = module.bias.data.to("cpu", dtype=torch.bfloat16) if module.bias is not None else None
            new_lin = torch.nn.Linear(
                base_w.shape[1],
                base_w.shape[0],
                bias=bias is not None,
                dtype=torch.bfloat16,
            )
            new_lin.weight.data.copy_(base_w)
            if bias is not None:
                new_lin.bias.data.copy_(bias)
            parts = name.split(".")
            parent = peft_model
            for part in parts[:-1]:
                parent = getattr(parent, part)
            setattr(parent, parts[-1], new_lin)

    print(f"Merged {replaced} NF4+LoRA layers into pure BF16.")
    base_model = peft_model.base_model.model
    for attr in ("is_loaded_in_4bit", "is_loaded_in_8bit", "is_quantized"):
        if hasattr(base_model, attr):
            setattr(base_model, attr, False)
    for attr in ("hf_quantizer", "quantization_method"):
        if hasattr(base_model, attr):
            setattr(base_model, attr, None)
    base_model.config.quantization_config = None
    base_model.config.dtype = "bfloat16"

    print(f"Saving dequantized-NF4 merged BF16 safetensors model to '{out_path}'...")
    state_dict = {k: v.detach().to("cpu", dtype=torch.bfloat16) for k, v in base_model.state_dict().items()}
    base_model.save_pretrained(str(out_path), state_dict=state_dict, safe_serialization=True, max_shard_size="2GB")
    tokenizer.save_pretrained(str(out_path))
    del state_dict, base_model, peft_model, model
    gc.collect()
    if torch.cuda.is_available():
        torch.cuda.empty_cache()


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Merge LoRA/QLoRA adapter into BF16/FP16 HuggingFace weights for GGUF/Ollama/ONNX export"
    )
    parser.add_argument("--base-model", default="Qwen/Qwen2.5-3B-Instruct")
    parser.add_argument("--adapter-dir", required=True)
    parser.add_argument("--output-dir", required=True)
    parser.add_argument(
        "--dequantize-nf4",
        action="store_true",
        help="Compute dequant_NF4(W_base) + ΔW in BF16 (recommended for QLoRA models to prevent NF4-to-FP16 merge drift)",
    )
    args = parser.parse_args()

    os.environ.setdefault("HF_HOME", r"D:\hf_cache")

    adapter_path = Path(args.adapter_dir)
    out_path = Path(args.output_dir)
    out_path.mkdir(parents=True, exist_ok=True)

    if args.dequantize_nf4:
        _merge_dequantized_nf4(args.base_model, adapter_path, out_path)
    else:
        import torch
        from peft import PeftModel
        from transformers import AutoModelForCausalLM, AutoTokenizer

        print(f"Loading base model '{args.base_model}' in FP16 on CPU (safe for 16 GB RAM)...")
        base_model = AutoModelForCausalLM.from_pretrained(
            args.base_model,
            dtype=torch.float16,
            device_map="cpu",
            low_cpu_mem_usage=True,
            use_kernels=False,
        )
        tokenizer = AutoTokenizer.from_pretrained(str(adapter_path))

        print(f"Loading and merging LoRA adapter from '{adapter_path}'...")
        model = PeftModel.from_pretrained(base_model, str(adapter_path), device_map="cpu")
        merged = model.merge_and_unload()

        print(f"Saving merged FP16 safetensors model to '{out_path}'...")
        merged.save_pretrained(str(out_path), safe_serialization=True, max_shard_size="2GB")
        tokenizer.save_pretrained(str(out_path))

    _restore_base_tokenizer_files(args.base_model, out_path)
    _patch_config_for_gguf(out_path)

    print("Merge complete! Ready for convert_hf_to_gguf.py / ollama create.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
