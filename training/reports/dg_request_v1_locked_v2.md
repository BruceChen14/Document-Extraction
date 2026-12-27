# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-27T10:32:07.391566+00:00`
- **Benchmark Samples:** `7`
- **Profiles Evaluated:** `dg-request-v1-lora-qwen3b-v2, dg-request-v1-prompt-llama31`

| Target Schema | Model Profile | Mode | N | Doc Exact Match | 95% Wilson CI | Field Match | Evidence Valid | False Auto-Approve | Avg Latency (ms) | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-qwen3b-v2` | `—` | 7 | 0.0% | [0.0%, 35.4%] | 12.7% | 93.1% | 0.0% | 36300.4 | 1480 |
| `DG_REQUEST_V1` | `dg-request-v1-prompt-llama31` | `prompt` | 7 | 0.0% | [0.0%, 35.4%] | 57.1% | 89.2% | 0.0% | 128203.7 | 5903 |
