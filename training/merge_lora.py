r"""
Merge a trained QLoRA adapter into its base HuggingFace model (FP16) so Ollama 0.17+
can directly import and quantize it to Q4_K_M via `ollama create ... -q Q4_K_M`.

Usage:
    $env:HF_HOME="D:\hf_cache"
    D:\llm_train_env\python.exe training/merge_lora.py `
      --base-model Qwen/Qwen2.5-3B-Instruct `
      --adapter-dir training/outputs/dg_request_qwen25_3b_v1/final_adapter `
      --output-dir training/outputs/dg_request_qwen25_3b_v1/merged_fp16
"""
from __future__ import annotations

import argparse
import os
from pathlib import Path


def main() -> int:
    parser = argparse.ArgumentParser(description="Merge LoRA adapter into FP16 HuggingFace weights for Ollama import")
    parser.add_argument("--base-model", default="Qwen/Qwen2.5-3B-Instruct")
    parser.add_argument("--adapter-dir", required=True)
    parser.add_argument("--output-dir", required=True)
    args = parser.parse_args()

    os.environ.setdefault("HF_HOME", r"D:\hf_cache")

    import torch
    from peft import PeftModel
    from transformers import AutoModelForCausalLM, AutoTokenizer

    adapter_path = Path(args.adapter_dir)
    out_path = Path(args.output_dir)
    out_path.mkdir(parents=True, exist_ok=True)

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

    # Transformers v5 nests rope_theta/rope_scaling under rope_parameters; mirror to top-level for Ollama GGUF converter
    import json
    cfg_file = out_path / "config.json"
    if cfg_file.exists():
        cfg_obj = json.loads(cfg_file.read_text(encoding="utf-8"))
        rope_params = cfg_obj.get("rope_parameters") or {}
        patched = False
        if rope_params.get("rope_theta") and "rope_theta" not in cfg_obj:
            cfg_obj["rope_theta"] = rope_params["rope_theta"]
            patched = True
        if rope_params.get("long_factor") and "rope_scaling" not in cfg_obj:
            cfg_obj["rope_scaling"] = rope_params
            patched = True
        if patched:
            cfg_file.write_text(json.dumps(cfg_obj, indent=2, ensure_ascii=False), encoding="utf-8")
            print(f"Patched top-level rope_theta/rope_scaling into {cfg_file} for Ollama compatibility.")

    print("Merge complete! Ready for `ollama create -q Q4_K_M`.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
