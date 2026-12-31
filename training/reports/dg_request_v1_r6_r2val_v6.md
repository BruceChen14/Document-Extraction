# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-31T12:16:57.210479+00:00`
- **Benchmark Samples:** `15`
- **Profiles Evaluated:** `dg-request-v1-lora-phi4mini-v6-q8`

| Target Schema | Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-phi4mini-v6-q8` | `finetuned` | 15/15 | **96.6%** | 97.2% / 96.0% | 95.7% | 88.1% | 89.9% | 87.5% | 6.7% | 11.1s | 1655 |
