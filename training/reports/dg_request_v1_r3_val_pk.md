# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-29T01:24:52.890798+00:00`
- **Benchmark Samples:** `10`
- **Profiles Evaluated:** `dg-request-v1-lora-qwen3b-v3, dg-request-v1-lora-phi4mini-v3, dg-request-v1-prompt-llama31`

| Target Schema | Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-phi4mini-v3` | `finetuned` | 10/10 | **92.6%** | 96.5% / 89.1% | 92.6% | 88.9% | 98.3% | 89.5% | 70.0% | 140.5s | 1088 |
| `DG_REQUEST_V1` | `dg-request-v1-lora-qwen3b-v3` | `finetuned` | 9/10 | **81.0%** | 96.4% / 69.8% | 81.0% | 80.0% | 95.1% | 68.8% | 10.0% | 10.5s | 1298 |
| `DG_REQUEST_V1` | `dg-request-v1-prompt-llama31` | `prompt` | 10/10 | **83.4%** | 79.9% / 87.1% | 82.5% | 63.3% | 88.8% | 88.8% | 0.0% | 139.5s | 5588 |
