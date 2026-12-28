# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-28T22:38:00.134939+00:00`
- **Benchmark Samples:** `4`
- **Profiles Evaluated:** `dg-request-v1-lora-qwen3b-v2, dg-request-v1-prompt-llama31`

| Target Schema | Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-qwen3b-v2` | `finetuned` | 4/4 | **85.2%** | 91.3% / 79.8% | 85.2% | 80.6% | 89.4% | 76.2% | 0.0% | 96.2s | 1187 |
| `DG_REQUEST_V1` | `dg-request-v1-prompt-llama31` | `prompt` | 4/4 | **83.5%** | 80.0% / 87.4% | 83.5% | 63.9% | 88.5% | 88.5% | 0.0% | 121.8s | 5480 |
