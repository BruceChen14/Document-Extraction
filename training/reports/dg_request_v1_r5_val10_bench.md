# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-31T08:18:49.837430+00:00`
- **Benchmark Samples:** `10`
- **Profiles Evaluated:** `dg-request-v1-lora-phi4mini-v5-q8`

| Target Schema | Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-phi4mini-v5-q8` | `finetuned` | 10/10 | **92.2%** | 95.2% / 89.4% | 92.0% | 48.8% | 97.3% | 88.6% | 60.0% | 12.1s | 1298 |
