# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-28T22:38:00.294881+00:00`
- **Benchmark Samples:** `7`
- **Profiles Evaluated:** `dg-request-v1-lora-qwen3b-v2, dg-request-v1-prompt-llama31`

| Target Schema | Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-qwen3b-v2` | `finetuned` | 2/7 | **17.5%** | 41.4% / 11.1% | 17.5% | 12.7% | 44.8% | 11.8% | 0.0% | 127.1s | 1480 |
| `DG_REQUEST_V1` | `dg-request-v1-prompt-llama31` | `prompt` | 7/7 | **84.5%** | 80.1% / 89.3% | 77.5% | 57.1% | 89.2% | 89.2% | 0.0% | 128.2s | 5903 |
