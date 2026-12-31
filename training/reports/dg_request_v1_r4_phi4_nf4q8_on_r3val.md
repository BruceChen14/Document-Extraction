# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-31T06:06:56.181255+00:00`
- **Benchmark Samples:** `10`
- **Profiles Evaluated:** `dg-request-v1-lora-phi4mini-v4-q8`

| Target Schema | Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-phi4mini-v4-q8` | `finetuned` | 10/10 | **77.7%** | 93.2% / 66.6% | 77.7% | 70.0% | 96.9% | 69.1% | 30.0% | 15.3s | 1088 |
