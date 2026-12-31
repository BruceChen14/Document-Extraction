# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-31T12:14:10.896599+00:00`
- **Benchmark Samples:** `10`
- **Profiles Evaluated:** `dg-request-v1-lora-phi4mini-v6-q8, dg-request-v1-lora-phi4mini-v5-q8`

| Target Schema | Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-phi4mini-v5-q8` | `finetuned` | 10/10 | **92.2%** | 95.2% / 89.4% | 92.0% | 94.4% | 97.3% | 88.6% | 10.0% | 13.3s | 1298 |
| `DG_REQUEST_V1` | `dg-request-v1-lora-phi4mini-v6-q8` | `finetuned` | 10/10 | **96.7%** | 99.1% / 94.4% | 96.7% | 93.3% | 99.1% | 93.9% | 20.0% | 11.9s | 1298 |
