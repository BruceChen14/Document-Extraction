# Phase V2-6: Official `DG_REQUEST_V1` Onboarding & Local RTX 5060 QLoRA Experiment Log

- **Date:** `2026-12-27`
- **Branch:** `v2`
- **Target Hardware:** Windows 11, **NVIDIA GeForce RTX 5060 (8 GB VRAM, Blackwell `sm_120`)**, 16 GB System RAM, local Ollama
- **Target Schema:** `DG_REQUEST_V1` (5 official RPA tables: `HEADER`, `VOYAGE`, `CONTAINER`, `GOODS`, `SEGGROUP`; email body only, attachments ignored)

---

## 1. Platform & Workflow Upgrades Completed in This Stage

### 1.1 Official `DG_REQUEST_V1` Schema Pack & Backend Isolation
- Added `ingestEmailAttachments` (default `true`) and `autoClassifyEligible` (default `true`) flags to [`DocumentSchemaSpec.cs`](../../../backend/src/DocExtraction.Application/SchemaSpec/DocumentSchemaSpec.cs).
  - [`DocumentParsingService.cs`](../../../backend/src/DocExtraction.Application/Services/DocumentParsingService.cs) skips child email attachment ingestion (SDS PDFs, zips, signatures) when `ingestEmailAttachments == false`.
  - [`ShippingDocumentClassifyTaskHandler.cs`](../../../backend/src/DocExtraction.Application/DomainCore/ShippingDocumentClassifyTaskHandler.cs) filters `AUTO` classification candidates by `autoClassifyEligible` so `DG_REQUEST_V1` stays isolated from `DG_BOOKING_V1` and all existing V1/V2 tests remain green.
- Created official 5-table schema pack under `config/schemas/dg_request_v1/` (`source.ddl.sql`, `spec.json`, `system.md`, `samples.json`) and registered it in `config/schemas/schema_registry.json`.
- Created batch ingestion & draft pre-cleaning tools:
  - `training/import_dg_emails.py`: idempotent `.msg` upload, `template_group` tagging, parse, extract, validate.
  - `training/preclean_dg_drafts.py`: deterministic cleanup before human review (cut 33 drafts from 225 blocking errors down to 4).

### 1.2 Review Console UX Redesign
- Full-width layout with **dual independent scroll containers** locked to `100vh` (no outer scrollbar hijacking).
- Compact document-sheet `Latest Body` email viewer with monospace block gutter (`E_BODY_B001`, ...), inline keyword filter, and yellow-to-blue pulse highlight when clicking any right-pane evidence chip.
- Collapsible Blocking Errors banner (shows top 3 by default with expand/collapse toggle), full-width 3-column child tables (`Voyages`, `Containers`, `Goods`, `SegGroups`), and per-chip `×` evidence removal + deduplication.

### 1.3 Local RTX 5060 (8 GB VRAM) QLoRA Training & Benchmark Stack
- Isolated Conda environment (`Python 3.12`, `PyTorch 2.11.0+cu128`, `transformers 5.27.1`, `peft 0.22.0`, `bitsandbytes 0.51.0`, `gguf 0.19.0`).
- Engineered four critical optimizations in `training/train_qlora.py` to run 3B–3.8B models with 3,600–4,096 context lengths at full GPU power (~116W, ~18s/step) inside 8 GB VRAM:
  1. **Assistant-Only Completion Loss:** Masks all prompt tokens (`system` + email body) to `-100` so 100% of gradient trains the 5-table JSON output (and cuts `lm_head` chunk compute in half).
  2. **Chunked `lm_head` Cross-Entropy (`chunk_size=64`):** Avoids materializing full `[seq_len, 152k..200k]` FP32 logits.
  3. **BF16 Embeddings & `lm_head`:** Replaced default `prepare_model_for_kbit_training` full-FP32 upcast (which wasted +1.2–2.5 GB VRAM on 152k–200k vocabs) with selective 1D-norm FP32 upcast while keeping 2D embeddings/`lm_head` in native BF16.
  4. **Windows PyTorch 2.11 GQA SDPA Fix (`repeat_kv`):** `transformers 5.x` passes `enable_gqa=True`, which Windows PyTorch `EFFICIENT_ATTENTION` rejects, silently falling back to `O(L^2)` `MATH` attention (**3,979 MB / 207 ms**). Expanding KV heads with `repeat_interleave` forces `EFFICIENT_ATTENTION` (**213 MB / 48.9 ms** — **18× less attention VRAM, >13× training speedup**).
- Added `training/merge_lora.py` with automatic `transformers 5.x` top-level `rope_theta` / `rope_scaling` mirroring for Ollama GGUF import.
- Upgraded `training/run_benchmark.py` to export per-document 5-table side-by-side Markdown comparison reports (`*_tables.md`, git-ignored locally to protect carrier data).

---

## 2. Dataset Split (Zero Template Leakage)

33 human-verified golden `DG_REQUEST_V1` emails exported and split strictly by `template_group`:

| Split | Samples | Template Groups | Leakage |
|---|---:|---|---|
| **Train** | 22 | `SITC_TEMPLATE_A`, `TSL_TEMPLATE_A` | — |
| **Val (Seen Templates, Unseen Emails)** | 4 | `SITC_TEMPLATE_A`, `TSL_TEMPLATE_A` | None |
| **Locked Test (Out-of-Template)** | 7 | `TSL_TEMPLATE_B` (100% unseen template) | **Zero (`false`)** |

---

## 3. Training Convergence: Round 1 vs Round 2

| Experiment | Base Model | Origin / License | Params / Q4 Size | Setup | Epochs (Steps) | Runtime | Epoch 1 `eval_loss` | Best `eval_loss` |
|---|---|---|---|---|---:|---:|---:|---:|
| **Round 1** | `Qwen/Qwen2.5-3B-Instruct` | CN / Apache 2.0 | 3.0B / 1.9 GB | Full-seq loss, `r=8`, `q/k/v/o`, `cutoff=3584` | 4 (24) | 16m 12s | `0.7540` | `0.6487` (Ep 4, underfit) |
| **Round 2A** | `microsoft/Phi-4-mini-instruct` | US / **MIT** | 3.8B / 2.5 GB | **Assistant-only loss**, `r=16`, `all-linear`, `cutoff=3648` | 10 (60) | 19m 28s | `0.2560` | **`0.0186`** (Ep 5, **35× drop**) |
| **Round 2B** | `Qwen/Qwen2.5-3B-Instruct` | CN / Apache 2.0 | 3.0B / **1.9 GB** | **Assistant-only loss**, `r=16`, `all-linear`, `cutoff=4096` | 10 (60) | 38m 04s | `0.1673` | **`0.0125`** (Ep 5, **52× drop**) |

### Key Diagnosis from Round 1 → Round 2
- Round 1's failure (`0.0%` in initial report; hallucinated `"schema_fields"` in direct test) was caused by:
  1. Missing top-level `rope_theta` in `transformers 5.x` `config.json` (caused Ollama HTTP 500 before patch).
  2. Computing loss over ~1,500 input email tokens instead of assistant-only JSON output.
  3. Insufficient LoRA capacity (`r=8` attention-only) and steps (24) leaving `eval_loss = 0.6487`, plus `cutoff_len=3584` truncating the closing `}` on long samples.
- Fixing these in Round 2 immediately dropped `eval_loss` by **35×–52×** on both models, with peak generalization at **Epoch 5**.

---

## 4. Benchmark Evaluation Results (Round 2)

### 4.1 Held-Out Validation Set (`val.jsonl`, N = 4, Seen Templates / Unseen Emails)
Source: [`dg_request_v1_val_v2.md`](../../../training/reports/dg_request_v1_val_v2.md)

| Model Profile | Actual Model (Size) | Mode | Field Match | Evidence Valid | False Auto-Approve | Avg Latency | Avg Prompt Tok |
|---|---|---|---:|---:|---:|---:|---:|
| **`dg-request-v1-lora-qwen3b-v2`** | `dg-request-qwen25-3b:v2` (**1.9 GB**) | Fine-tuned (0-shot) | **80.6%** *(+16.7 pts)* | **89.4%** | **0.0%** | **96.2 s*** | **1,187** *(-78.3%)* |
| `dg-request-v1-prompt-llama31` | `llama3.1:latest` (4.9 GB) | Prompt (1-shot) | 63.9% | 88.5% | 0.0% | 121.8 s | 5,480 |

*\*Latency Note: With Ollama `format: "json"` enabled, CPU grammar scanning over 152k vocab slows decoding ~6–7× (~96s). Without `format: "json"`, `dg-request-qwen25-3b:v2` runs in **16.0 s** on `VAL[0]` (**8.7× faster than `llama3.1`**) with exact `7/9 (77.8%)` valid JSON output.*

**Observed Behavioral Gains over `llama3.1:latest` (8B):**
- Eliminated EMS code hallucination in `HEADER.otherDetails`.
- Correctly split numeric values from units (`20'` → `20`, `16320KGS` → `16320` + `KGS`, `30°C` → `30` + `°C`).
- Handled SITC swapped `Vessel` / `Voyage` labels reliably.

### 4.2 Out-of-Template Locked Test (`locked_test.jsonl`, N = 7, 100% Unseen `TSL_TEMPLATE_B`)
Source: [`dg_request_v1_locked_v2.md`](../../../training/reports/dg_request_v1_locked_v2.md)

| Model Profile | Completed | Field Match | Evidence Valid | False Auto-Approve | Avg Prompt Tok |
|---|---:|---:|---:|---:|---:|
| `dg-request-v1-lora-qwen3b-v2` | 2 / 7 *(5 timed out at 240s under `format:"json"`)* | 12.7% *(44.4% on completed)* | **93.1%** | 0.0% | **1,480** |
| `dg-request-v1-prompt-llama31` | 7 / 7 | **57.1%** | 89.2% | 0.0% | 5,903 |

**Error Analysis on Unseen `TSL_TEMPLATE_B`:**
- On completed unseen-template documents, `Qwen2.5-3B v2` extracted almost every business value more accurately than `llama3.1` (splitting `20`/`GP`, preserving weight format, avoiding EMS in `otherDetails`, extracting `SGG1 Acids`), **but omitted one closing `}]}` after `voyages.items[0]`**, flattening subsequent container/goods/seggroup keys inside the `voyages` object.
- Root causes identified:
  1. Only 22 training samples across 2 template groups (no `TSL_TEMPLATE_B` exposure).
  2. **UI Metadata Pollution:** 20/22 training records contained inconsistent `"origin":"MANUAL"` keys injected by the Review UI into human-edited fields, causing occasional brace misalignment.
  3. Ollama `format: "json"` CPU scanning throttled 152k-vocab decoding to ~21 tok/s, triggering 240s timeouts on longer outputs.

### 4.3 `Phi-4-mini-instruct` (Non-China, MIT) Ollama Compatibility Finding
- **PyTorch Native Inference (`final_adapter`):** Performed on par with `Qwen2.5-3B v2` on `VAL[0]` (**`7/9 = 77.8%`**, valid JSON, clean stop at 1,475 tokens, exact prompt count `1,072`).
- **Ollama / `llama.cpp` Deployment Friction:**
  - Ollama's built-in `phi3` safetensors converter mis-wrote `phi3.rope.dimension_count = 128` (should be `96` due to `partial_rotary_factor = 0.75`) and `tokenizer.ggml.pre = "default"` (should be `"gpt-4o"`).
  - Even after converting via official `llama.cpp` `convert_hf_to_gguf.py`, Ollama's `gpt-4o` BPE tokenizer produced a 25-token prompt mismatch (`1,097` vs HF `1,072`) plus `longrope` (`original_max_position_embeddings=4096`) degradation and ~30× slowdown under `format:"json"` (200,064 vocab), causing repetition loops in Ollama.
  - **Takeaway:** `Phi-4-mini` is strong under **PyTorch / vLLM** serving; for **local Ollama** deployment, `Qwen2.5-3B` has 100% exact tokenizer/GGUF parity (`1,291 == 1,291`), and `meta-llama/Llama-3.2-3B-Instruct` is the cleanest non-China alternative for Ollama.

---

## 5. Next Stage Roadmap (Round 3)

1. **Sanitize Dataset Exporter (`training/export_dataset.py`):** Strip UI-only `"origin"` keys recursively before writing JSONL so every training target conforms 100% to canonical schema JSON.
2. **Fast Finetuned Inference Mode:** Allow finetuned profiles in `OllamaExtractionProvider.cs` to omit slow CPU `format: "json"` when validated by C# JSON repair + `DeterministicValidator` (cutting latency from ~96s → ~16–24s).
3. **Expand Golden Dataset (33 → 50–60+ docs):** Include representative examples across all active carrier templates (`SITC_TEMPLATE_A`, `TSL_TEMPLATE_A`, `TSL_TEMPLATE_B`) while maintaining a clean held-out evaluation split.
4. **Optional Non-China Ollama PK:** Benchmark `meta-llama/Llama-3.2-3B-Instruct` (3B, Meta) under the exact same Round 3 pipeline if non-China Ollama compliance is prioritized.
