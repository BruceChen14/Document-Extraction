# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-29T07:04:55.292347+00:00`
- **Benchmark Samples:** `10`
- **Profiles Evaluated:** `dg-request-v1-lora-phi4mini-v3-q8`

| Target Schema | Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-phi4mini-v3-q8` | `finetuned` | 10/10 | **91.6%** | 96.1% / 87.5% | 91.6% | 87.8% | 97.2% | 87.3% | 50.0% | 17.2s | 1088 |
