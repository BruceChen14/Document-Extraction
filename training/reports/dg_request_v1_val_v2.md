# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-27T09:51:00.637137+00:00`
- **Benchmark Samples:** `4`
- **Profiles Evaluated:** `dg-request-v1-lora-qwen3b-v2, dg-request-v1-prompt-llama31`

| Target Schema | Model Profile | Mode | N | Doc Exact Match | 95% Wilson CI | Field Match | Evidence Valid | False Auto-Approve | Avg Latency (ms) | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-qwen3b-v2` | `finetuned` | 4 | 0.0% | [0.0%, 49.0%] | 80.6% | 89.4% | 0.0% | 96244.2 | 1187 |
| `DG_REQUEST_V1` | `dg-request-v1-prompt-llama31` | `prompt` | 4 | 0.0% | [0.0%, 49.0%] | 63.9% | 88.5% | 0.0% | 121759.2 | 5480 |
