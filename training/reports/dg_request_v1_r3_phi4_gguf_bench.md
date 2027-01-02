# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-29T05:14:19.937829+00:00`
- **Benchmark Samples:** `10`
- **Profiles Evaluated:** `dg-request-v1-lora-phi4mini-v3-q8, dg-request-v1-lora-phi4mini-v3-q4km`

| Target Schema | Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-phi4mini-v3-q4km` | `finetuned` | 4/10 | **14.6%** | 80.7% / 8.0% | 14.6% | 22.2% | 100.0% | 10.0% | 0.0% | 26.4s | 1090 |
| `DG_REQUEST_V1` | `dg-request-v1-lora-phi4mini-v3-q8` | `finetuned` | 8/10 | **67.3%** | 90.3% / 53.7% | 67.3% | 58.9% | 96.2% | 57.2% | 10.0% | 19.3s | 1093 |
