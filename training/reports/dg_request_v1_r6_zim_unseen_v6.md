# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-31T12:18:57.233020+00:00`
- **Benchmark Samples:** `15`
- **Profiles Evaluated:** `dg-request-v1-lora-phi4mini-v6-q8`

| Target Schema | Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-phi4mini-v6-q8` | `finetuned` | 14/15 | **65.5%** | 62.6% / 68.6% | 65.5% | 66.7% | 87.6% | 81.8% | 0.0% | 8.5s | 764 |
