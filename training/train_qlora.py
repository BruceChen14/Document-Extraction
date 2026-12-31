r"""
Phase V2-6 Local QLoRA SFT Trainer (Tuned for Windows + RTX 5060 8 GB VRAM).

Supports:
- Assistant-Only Completion Loss (masks prompt tokens to -100 so 100% of gradient trains JSON output)
- 256-token Chunked lm_head Cross-Entropy (fits 152k–200k vocab models like Qwen2.5 & Phi-4-mini in 8 GB VRAM)
- Model-agnostic ChatML / HF chat template formatting (Qwen2.5-3B, Phi-4-mini, Llama-3.2, etc.)

Usage:
    # 1. Verify CUDA / RTX 5060 / bitsandbytes / PEFT readiness:
    D:\llm_train_env\python.exe training/train_qlora.py --check-env

    # 2. Train from YAML config:
    D:\llm_train_env\python.exe training/train_qlora.py --config training/configs/qlora_dg_request_rtx5060_phi4mini_v2.yaml
"""
from __future__ import annotations

import argparse
import inspect
import json
import os
import re
import time
from pathlib import Path
from typing import Any, Optional


def check_environment() -> int:
    import torch
    import transformers
    import peft
    import trl
    import bitsandbytes as bnb

    print(f"PyTorch:        {torch.__version__}")
    print(f"CUDA available: {torch.cuda.is_available()}")
    if torch.cuda.is_available():
        props = torch.cuda.get_device_properties(0)
        print(f"GPU:            {props.name} ({props.total_memory / (1024**3):.2f} GB VRAM, sm_{props.major}{props.minor})")
        x = torch.randn((256, 256), device="cuda", dtype=torch.bfloat16)
        y = x @ x.T
        torch.cuda.synchronize()
        print(f"BF16 matmul OK: shape={tuple(y.shape)}, mean={y.mean().item():.4f}")
    print(f"Transformers:   {transformers.__version__}")
    print(f"PEFT:           {peft.__version__}")
    print(f"TRL:            {trl.__version__}")
    print(f"bitsandbytes:   {bnb.__version__}")
    print(f"HF_HOME:        {os.environ.get('HF_HOME', '(default)')}")
    return 0 if torch.cuda.is_available() else 1


def load_jsonl(path: str | Path) -> list[dict[str, Any]]:
    records: list[dict[str, Any]] = []
    with Path(path).open("r", encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if line:
                records.append(json.loads(line))
    return records


def build_tokenized_dataset(
    records: list[dict[str, Any]],
    tokenizer: Any,
    cutoff_len: int,
    completion_only_loss: bool,
    split_name: str,
    skip_truncated: bool = False,
) -> list[dict[str, list[int]]]:
    items: list[dict[str, list[int]]] = []
    prompt_lens: list[int] = []
    comp_lens: list[int] = []
    total_lens: list[int] = []
    truncated = 0
    skipped = 0

    for rec in records:
        msgs = rec["messages"]
        if len(msgs) < 2 or msgs[-1].get("role") != "assistant":
            raise ValueError(f"Expected final message to be assistant in sample {rec.get('sample_id')}")

        full_text = tokenizer.apply_chat_template(msgs, tokenize=False, add_generation_prompt=False)
        prompt_text = tokenizer.apply_chat_template(msgs[:-1], tokenize=False, add_generation_prompt=True)
        if not full_text.startswith(prompt_text):
            raise ValueError(
                f"Chat template full_text does not start with prompt_text for sample {rec.get('sample_id')}."
            )
        comp_text = full_text[len(prompt_text) :]

        prompt_ids = tokenizer(prompt_text, add_special_tokens=False)["input_ids"]
        comp_ids = tokenizer(comp_text, add_special_tokens=False)["input_ids"]

        raw_total = len(prompt_ids) + len(comp_ids)
        if raw_total > cutoff_len:
            if skip_truncated:
                skipped += 1
                continue
            truncated += 1

        input_ids = (prompt_ids + comp_ids)[:cutoff_len]
        attention_mask = [1] * len(input_ids)
        if completion_only_loss:
            labels = ([-100] * len(prompt_ids) + comp_ids)[:cutoff_len]
        else:
            labels = list(input_ids)

        active_labels = sum(1 for y in labels if y != -100)
        if active_labels == 0:
            raise ValueError(
                f"Sample {rec.get('sample_id')} has 0 unmasked assistant tokens after cutoff_len={cutoff_len} "
                f"(prompt_len={len(prompt_ids)}). Increase cutoff_len."
            )

        prompt_lens.append(len(prompt_ids))
        comp_lens.append(active_labels)
        total_lens.append(len(input_ids))
        items.append(
            {
                "input_ids": input_ids,
                "attention_mask": attention_mask,
                "labels": labels,
            }
        )

    if items:
        print(
            f"[{split_name}] N={len(items)} (skipped_over_cutoff={skipped}) | completion_only={completion_only_loss} | "
            f"prompt={min(prompt_lens)}..{max(prompt_lens)} | "
            f"active_loss_toks={min(comp_lens)}..{max(comp_lens)} | "
            f"total={min(total_lens)}..{max(total_lens)} | truncated={truncated}"
        )
    return items


def find_latest_checkpoint(output_dir: str | Path) -> Optional[str]:
    """Finds the highest-numbered checkpoint-* directory under output_dir for resume."""
    root = Path(output_dir)
    if not root.exists():
        return None
    numbered: list[tuple[int, Path]] = []
    for child in root.iterdir():
        if child.is_dir():
            m = re.match(r"^checkpoint-(\d+)$", child.name)
            if m:
                numbered.append((int(m.group(1)), child))
    if not numbered:
        return None
    numbered.sort(key=lambda x: x[0])
    return str(numbered[-1][1])


def train_from_config(
    config_path: str | Path,
    resume_from_checkpoint: Optional[str] = None,
    save_every_minutes_override: Optional[float] = None,
) -> int:
    # Mitigate CUDA caching-allocator fragmentation across variable-length samples on 8 GB Windows WDDM GPUs.
    # Must be set before importing torch so the CUDA allocator picks it up at initialization.
    os.environ.setdefault("PYTORCH_ALLOC_CONF", "max_split_size_mb:128")

    import yaml
    import torch
    import torch.nn.functional as F
    from torch.utils.checkpoint import checkpoint as grad_checkpoint
    from datasets import Dataset
    from peft import LoraConfig, get_peft_model
    from transformers import (
        AutoModelForCausalLM,
        AutoTokenizer,
        BitsAndBytesConfig,
        Trainer,
        TrainerCallback,
        TrainingArguments,
    )

    os.environ.setdefault("HF_HOME", r"D:\hf_cache")
    os.environ.setdefault("TOKENIZERS_PARALLELISM", "false")
    torch.backends.cuda.matmul.allow_tf32 = True
    torch.backends.cudnn.allow_tf32 = True

    # Windows PyTorch SDPA EFFICIENT_ATTENTION does not support enable_gqa=True directly and silently
    # falls back to O(L^2) MATH attention (~4 GB peak). Expanding KV heads hits EFFICIENT_ATTENTION (~213 MB).
    _orig_sdpa = F.scaled_dot_product_attention

    def _gqa_efficient_sdpa(query, key, value, attn_mask=None, dropout_p=0.0, is_causal=False, scale=None, enable_gqa=False):
        if enable_gqa and query.dim() == 4 and key.dim() == 4 and query.shape[1] != key.shape[1]:
            rep = query.shape[1] // key.shape[1]
            key = key.repeat_interleave(rep, dim=1)
            value = value.repeat_interleave(rep, dim=1)
            enable_gqa = False
        return _orig_sdpa(
            query,
            key,
            value,
            attn_mask=attn_mask,
            dropout_p=dropout_p,
            is_causal=is_causal,
            scale=scale,
            enable_gqa=enable_gqa,
        )

    F.scaled_dot_product_attention = _gqa_efficient_sdpa

    cfg = yaml.safe_load(Path(config_path).read_text(encoding="utf-8"))
    model_id = cfg["model_name_or_path"]
    train_file = Path(cfg["train_file"])
    val_file = Path(cfg["val_file"])
    output_dir = Path(cfg["output_dir"])
    cutoff_len = int(cfg.get("cutoff_len", 4096))
    completion_only_loss = bool(cfg.get("completion_only_loss", True))

    if not train_file.exists():
        raise FileNotFoundError(f"Train JSONL not found: {train_file}. Run training/export_dataset.py first.")

    train_records = load_jsonl(train_file)
    val_records = load_jsonl(val_file) if val_file.exists() else []
    if not train_records:
        raise ValueError(f"Train JSONL is empty: {train_file}")

    print(f"Base model: {model_id} | cutoff_len={cutoff_len} | completion_only_loss={completion_only_loss} | output={output_dir}")

    tokenizer = AutoTokenizer.from_pretrained(model_id, trust_remote_code=False)
    if tokenizer.pad_token is None:
        tokenizer.pad_token = tokenizer.eos_token
    tokenizer.padding_side = "right"

    skip_truncated = bool(cfg.get("skip_truncated", False))
    train_items = build_tokenized_dataset(train_records, tokenizer, cutoff_len, completion_only_loss, "train", skip_truncated=skip_truncated)
    val_items = build_tokenized_dataset(val_records, tokenizer, cutoff_len, completion_only_loss, "val", skip_truncated=skip_truncated) if val_records else []

    train_ds = Dataset.from_list(train_items)
    val_ds = Dataset.from_list(val_items) if val_items else None

    use_bf16 = bool(cfg.get("bf16", True)) and torch.cuda.is_bf16_supported()
    compute_dtype = torch.bfloat16 if use_bf16 else torch.float16

    bnb_config = BitsAndBytesConfig(
        load_in_4bit=True,
        bnb_4bit_quant_type="nf4",
        bnb_4bit_compute_dtype=compute_dtype,
        bnb_4bit_use_double_quant=True,
    )

    model = AutoModelForCausalLM.from_pretrained(
        model_id,
        quantization_config=bnb_config,
        device_map="auto",
        dtype=compute_dtype,
        attn_implementation="sdpa",
        use_kernels=False,
    )
    model.config.use_cache = False
    for param in model.parameters():
        param.requires_grad = False
        # Keep large 2D embed_tokens/lm_head in BF16 (saves 1.2-2.5 GB VRAM on 152k-200k vocabs);
        # only upcast 1D norm weights to FP32 for numerical stability.
        if param.ndim == 1 and param.dtype in (torch.float16, torch.bfloat16):
            param.data = param.data.to(torch.float32)

    if bool(cfg.get("gradient_checkpointing", True)):
        if hasattr(model, "enable_input_require_grads"):
            model.enable_input_require_grads()
        if hasattr(model, "activation_checkpointing_enable"):
            model.activation_checkpointing_enable(activation_checkpointing_kwargs={"use_reentrant": False})
        else:
            model.gradient_checkpointing_enable(gradient_checkpointing_kwargs={"use_reentrant": False})
    if torch.cuda.is_available():
        torch.cuda.empty_cache()

    lora_target = cfg.get("lora_target", "all")
    target_modules = (
        "all-linear"
        if isinstance(lora_target, str) and lora_target in {"all", "all-linear"}
        else lora_target
    )
    peft_config = LoraConfig(
        r=int(cfg.get("lora_rank", 16)),
        lora_alpha=int(cfg.get("lora_alpha", 32)),
        lora_dropout=float(cfg.get("lora_dropout", 0.05)),
        bias="none",
        task_type="CAUSAL_LM",
        target_modules=target_modules,
    )
    model = get_peft_model(model, peft_config)
    model.print_trainable_parameters()

    pad_token_id = tokenizer.pad_token_id if tokenizer.pad_token_id is not None else 0

    def pad_collator(features: list[dict[str, Any]]) -> dict[str, torch.Tensor]:
        max_len = max(len(f["input_ids"]) for f in features)
        batch_input_ids = []
        batch_attn = []
        batch_labels = []
        for f in features:
            pad_n = max_len - len(f["input_ids"])
            batch_input_ids.append(f["input_ids"] + [pad_token_id] * pad_n)
            batch_attn.append(f["attention_mask"] + [0] * pad_n)
            batch_labels.append(f["labels"] + [-100] * pad_n)
        return {
            "input_ids": torch.tensor(batch_input_ids, dtype=torch.long),
            "attention_mask": torch.tensor(batch_attn, dtype=torch.long),
            "labels": torch.tensor(batch_labels, dtype=torch.long),
        }

    ta_sig = inspect.signature(TrainingArguments.__init__).parameters
    eval_strategy = str(cfg.get("eval_strategy", "epoch"))
    save_strategy = str(cfg.get("save_strategy", eval_strategy))

    ta_kwargs: dict[str, Any] = {
        "output_dir": str(output_dir),
        "per_device_train_batch_size": int(cfg.get("per_device_train_batch_size", 1)),
        "per_device_eval_batch_size": 1,
        "gradient_accumulation_steps": int(cfg.get("gradient_accumulation_steps", 4)),
        "learning_rate": float(cfg.get("learning_rate", 3.0e-4)),
        "num_train_epochs": float(cfg.get("num_train_epochs", 10.0)),
        "lr_scheduler_type": str(cfg.get("lr_scheduler_type", "cosine")),
        "optim": str(cfg.get("optim", "paged_adamw_8bit")),
        "bf16": use_bf16,
        "fp16": not use_bf16,
        "gradient_checkpointing": bool(cfg.get("gradient_checkpointing", True)),
        "logging_steps": int(cfg.get("logging_steps", 1)),
        "save_strategy": save_strategy,
        "save_total_limit": int(cfg.get("save_total_limit", 4)),
        "save_only_model": bool(cfg.get("save_only_model", False)),
        "report_to": "none",
        "remove_unused_columns": False,
        "prediction_loss_only": True,
        "metric_for_best_model": "eval_loss",
        "greater_is_better": False,
        "seed": int(cfg.get("seed", 42)),
    }

    if save_strategy == "steps":
        ta_kwargs["save_steps"] = int(cfg.get("save_steps", 10))

    if "warmup_steps" in cfg and "warmup_steps" in ta_sig:
        ta_kwargs["warmup_steps"] = int(cfg["warmup_steps"])
    elif "warmup_ratio" in ta_sig:
        ta_kwargs["warmup_ratio"] = float(cfg.get("warmup_ratio", 0.08))
    elif "warmup_steps" in ta_sig:
        ta_kwargs["warmup_steps"] = int(cfg.get("warmup_steps", 4))

    if val_ds is not None and len(val_ds) > 0:
        ta_kwargs["eval_strategy"] = eval_strategy
        if eval_strategy == "steps":
            ta_kwargs["eval_steps"] = int(cfg.get("eval_steps", 10))
        ta_kwargs["load_best_model_at_end"] = bool(cfg.get("load_best_model_at_end", True))

    if "eval_strategy" not in ta_sig and "evaluation_strategy" in ta_sig and "eval_strategy" in ta_kwargs:
        ta_kwargs["evaluation_strategy"] = ta_kwargs.pop("eval_strategy")
    if "gradient_checkpointing_kwargs" in ta_sig:
        ta_kwargs["gradient_checkpointing_kwargs"] = {"use_reentrant": False}
    torch_empty_cache_steps = cfg.get("torch_empty_cache_steps", 1)
    if (
        torch_empty_cache_steps is not None
        and int(torch_empty_cache_steps) > 0
        and "torch_empty_cache_steps" in ta_sig
    ):
        ta_kwargs["torch_empty_cache_steps"] = int(torch_empty_cache_steps)

    ta_kwargs = {k: v for k, v in ta_kwargs.items() if k in ta_sig}
    training_args = TrainingArguments(**ta_kwargs)

    class ChunkedLossTrainer(Trainer):
        """Computes exact lm_head + cross-entropy in 256-token chunks over unmasked assistant tokens only."""

        def __init__(self, *args, **kwargs):
            super().__init__(*args, **kwargs)
            self.model_accepts_loss_kwargs = False

        def compute_loss(self, model, inputs, return_outputs=False, num_items_in_batch=None):
            labels = inputs.get("labels")
            base = model.get_base_model() if hasattr(model, "get_base_model") else model
            if labels is None or not (hasattr(base, "model") and hasattr(base, "lm_head")):
                return super().compute_loss(model, inputs, return_outputs=return_outputs, num_items_in_batch=num_items_in_batch)

            model_inputs = {k: v for k, v in inputs.items() if k != "labels"}
            # For unpadded batch_size=1, omit all-ones attention_mask so SDPA takes fast is_causal=True path
            attn_mask = model_inputs.get("attention_mask")
            if attn_mask is not None and attn_mask.shape[0] == 1 and bool(torch.all(attn_mask == 1)):
                model_inputs.pop("attention_mask", None)
            outputs = base.model(**model_inputs, use_cache=False)
            hidden_states = outputs[0]

            shift_labels = labels[:, 1:]
            valid_mask = shift_labels != -100
            valid_hidden = hidden_states[:, :-1, :][valid_mask]
            valid_labels = shift_labels[valid_mask]
            del outputs, hidden_states, shift_labels, valid_mask

            total_tokens = int(valid_labels.numel())
            if total_tokens == 0:
                loss = valid_hidden.sum() * 0.0
                return (loss, {"loss": loss}) if return_outputs else loss

            lm_head = base.lm_head
            chunk_size = int(cfg.get("loss_chunk_size", 64))
            total_loss = valid_hidden.new_zeros((), dtype=torch.float32)

            def _chunk_ce(h_chunk, y_chunk):
                logits = lm_head(h_chunk.to(lm_head.weight.dtype)).float()
                return F.cross_entropy(logits, y_chunk, reduction="sum")

            for start in range(0, total_tokens, chunk_size):
                h_c = valid_hidden[start : start + chunk_size]
                y_c = valid_labels[start : start + chunk_size]
                if model.training and torch.is_grad_enabled():
                    chunk_loss = grad_checkpoint(_chunk_ce, h_c, y_c, use_reentrant=False)
                else:
                    chunk_loss = _chunk_ce(h_c, y_c)
                total_loss = total_loss + chunk_loss

            loss = total_loss / float(total_tokens)
            if not model.training:
                del valid_hidden, valid_labels
            return (loss, {"loss": loss}) if return_outputs else loss

    save_every_minutes = (
        float(save_every_minutes_override)
        if save_every_minutes_override is not None
        else float(cfg.get("save_every_minutes", 30.0))
    )

    class PeriodicTimeSaveCallback(TrainerCallback):
        """Triggers full Trainer checkpoint save every `interval_minutes` wall-clock minutes."""

        def __init__(self, interval_minutes: float) -> None:
            self.interval_sec = max(0.0, float(interval_minutes) * 60.0)
            self._last_save_ts = time.monotonic()

        def on_train_begin(self, args, state, control, **kwargs):
            self._last_save_ts = time.monotonic()
            if self.interval_sec > 0:
                print(f"[AutoSave] Periodic checkpoint enabled: every {self.interval_sec / 60.0:.1f} min")
            return control

        def on_save(self, args, state, control, **kwargs):
            self._last_save_ts = time.monotonic()
            return control

        def on_step_end(self, args, state, control, **kwargs):
            if self.interval_sec <= 0 or state.global_step <= 0:
                return control
            elapsed = time.monotonic() - self._last_save_ts
            if elapsed >= self.interval_sec:
                print(
                    f"[AutoSave] {elapsed / 60.0:.1f} min elapsed at step {state.global_step} "
                    f"(epoch {state.epoch:.2f}) -> triggering checkpoint save..."
                )
                control.should_save = True
                self._last_save_ts = time.monotonic()
            return control

    class BestAdapterBackupCallback(TrainerCallback):
        """Mirrors the best eval_loss LoRA adapter to <output_dir>/best_adapter so save_total_limit never evicts it."""

        def __init__(self, backup_dir: Path, tok: Any) -> None:
            self.backup_dir = backup_dir
            self.tok = tok
            self.best_loss: Optional[float] = None

        def on_evaluate(self, args, state, control, metrics=None, model=None, **kwargs):
            if not metrics or "eval_loss" not in metrics or model is None:
                return control
            val = float(metrics["eval_loss"])
            if self.best_loss is None or val < self.best_loss:
                self.best_loss = val
                self.backup_dir.mkdir(parents=True, exist_ok=True)
                model.save_pretrained(str(self.backup_dir))
                self.tok.save_pretrained(str(self.backup_dir))
                (self.backup_dir / "best_eval_meta.json").write_text(
                    json.dumps(
                        {"eval_loss": val, "global_step": state.global_step, "epoch": state.epoch},
                        indent=2,
                    ),
                    encoding="utf-8",
                )
                print(
                    f"[BestBackup] New best eval_loss={val:.4f} at step {state.global_step} "
                    f"(epoch {state.epoch:.2f}) -> saved to {self.backup_dir}"
                )
            return control

    class CudaCacheCleanupCallback(TrainerCallback):
        """Releases fragmented CUDA caching-allocator blocks between micro-batches/steps/evals to prevent WDDM RAM spillover."""

        @staticmethod
        def _flush() -> None:
            if torch.cuda.is_available():
                torch.cuda.empty_cache()

        def on_substep_end(self, args, state, control, **kwargs):
            self._flush()
            return control

        def on_step_end(self, args, state, control, **kwargs):
            self._flush()
            return control

        def on_evaluate(self, args, state, control, **kwargs):
            self._flush()
            return control

        def on_save(self, args, state, control, **kwargs):
            self._flush()
            return control

    callbacks = [
        CudaCacheCleanupCallback(),
        PeriodicTimeSaveCallback(save_every_minutes),
        BestAdapterBackupCallback(output_dir / "best_adapter", tokenizer),
    ]

    trainer_sig = inspect.signature(Trainer.__init__).parameters
    trainer_kwargs: dict[str, Any] = {
        "model": model,
        "args": training_args,
        "train_dataset": train_ds,
        "eval_dataset": val_ds,
        "data_collator": pad_collator,
        "callbacks": callbacks,
    }
    if "processing_class" in trainer_sig:
        trainer_kwargs["processing_class"] = tokenizer
    elif "tokenizer" in trainer_sig:
        trainer_kwargs["tokenizer"] = tokenizer

    resolved_resume: Optional[str | bool] = None
    if resume_from_checkpoint:
        if str(resume_from_checkpoint).strip().lower() == "auto":
            found = find_latest_checkpoint(output_dir)
            if found:
                print(f"[Resume] Auto-detected latest checkpoint: {found}")
                resolved_resume = found
            else:
                print(f"[Resume] No existing checkpoint found under {output_dir}; starting fresh.")
        else:
            resolved_resume = str(resume_from_checkpoint)
            print(f"[Resume] Resuming from checkpoint: {resolved_resume}")

    trainer = ChunkedLossTrainer(**trainer_kwargs)
    trainer.train(resume_from_checkpoint=resolved_resume)

    # Save training history summary for easy inspection
    output_dir.mkdir(parents=True, exist_ok=True)
    history_path = output_dir / "train_history.json"
    history_path.write_text(
        json.dumps(trainer.state.log_history, indent=2, ensure_ascii=False),
        encoding="utf-8",
    )

    adapter_dir = output_dir / "final_adapter"
    adapter_dir.mkdir(parents=True, exist_ok=True)
    trainer.model.save_pretrained(str(adapter_dir))
    tokenizer.save_pretrained(str(adapter_dir))
    print(f"\nTraining complete! LoRA adapter saved to: {adapter_dir}")
    print(f"Best checkpoint: {trainer.state.best_model_checkpoint} | Best eval_loss: {trainer.state.best_metric}")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Local RTX 5060 QLoRA Trainer for Document Extraction V2")
    parser.add_argument("--check-env", action="store_true", help="Verify PyTorch CUDA / RTX 5060 / QLoRA libraries")
    parser.add_argument("--config", default=None, help="Path to YAML training config")
    parser.add_argument(
        "--resume-from-checkpoint",
        default=None,
        help="Path to checkpoint dir or 'auto' to resume from latest checkpoint-* in output_dir",
    )
    parser.add_argument(
        "--save-every-minutes",
        type=float,
        default=None,
        help="Wall-clock minutes between automatic checkpoint saves (default: 30, <=0 disables)",
    )
    args = parser.parse_args()

    if args.check_env:
        return check_environment()
    if not args.config:
        parser.error("Provide either --check-env or --config <yaml_path>.")
    return train_from_config(
        args.config,
        resume_from_checkpoint=args.resume_from_checkpoint,
        save_every_minutes_override=args.save_every_minutes,
    )


if __name__ == "__main__":
    raise SystemExit(main())
