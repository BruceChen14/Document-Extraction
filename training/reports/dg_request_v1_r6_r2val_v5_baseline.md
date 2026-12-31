# Benchmark Evaluation Report

- **Generated (UTC):** `2026-12-31T11:16:58.572738+00:00`
- **Benchmark Samples:** `15`
- **Profiles Evaluated:** `dg-request-v1-lora-phi4mini-v5-q8`

| Target Schema | Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `DG_REQUEST_V1` | `dg-request-v1-lora-phi4mini-v5-q8` | `finetuned` | 6/15 | **21.3%** | 66.7% / 12.7% | 20.3% | 27.4% | 85.6% | 16.3% | 0.0% | 15.9s | 1672 |
