# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-31T08:16:48.113297+00:00`
- **Benchmark Samples:** `10`
- **Profiles Evaluated:** `dg-request-v1-lora-phi4mini-v5-q8`

| Target Schema | Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-phi4mini-v5-q8` | `finetuned` | 10/10 | **85.0%** | 94.1% / 77.5% | 85.0% | 68.9% | 99.2% | 81.7% | 60.0% | 9.2s | 1089 |
