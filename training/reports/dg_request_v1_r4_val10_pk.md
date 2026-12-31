# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-31T06:14:08.260273+00:00`
- **Benchmark Samples:** `10`
- **Profiles Evaluated:** `dg-request-v1-lora-phi4mini-v4-q8, dg-request-v1-lora-phi4mini-v3-q8`

| Target Schema | Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-phi4mini-v3-q8` | `finetuned` | 10/10 | **71.5%** | 73.2% / 69.9% | 71.2% | 46.3% | 97.7% | 86.8% | 30.0% | 22.2s | 1297 |
| `DG_REQUEST_V1` | `dg-request-v1-lora-phi4mini-v4-q8` | `finetuned` | 10/10 | **71.6%** | 92.9% / 58.2% | 71.2% | 46.3% | 96.0% | 59.8% | 10.0% | 15.2s | 1297 |
