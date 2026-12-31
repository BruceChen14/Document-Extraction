# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-31T11:06:35.068257+00:00`
- **Benchmark Samples:** `15`
- **Profiles Evaluated:** `dg-request-v1-lora-phi4mini-v5-q8`

| Target Schema | Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-phi4mini-v5-q8` | `finetuned` | 14/15 | **52.9%** | 52.7% / 53.0% | 52.9% | 65.2% | 81.9% | 71.8% | 0.0% | 10.4s | 764 |
