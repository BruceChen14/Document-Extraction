# Phase V2-6：Round 4 ～ Round 6（`v4` → `v5` → `v6`）QLoRA 演進、協議瘦身與多版型泛化里程碑報告

- **涵蓋期間：** `2026-12-30` ～ `2026-12-31`
- **基準分支：** `v2`（里程碑 commit `6e8a4fe`，已合併回 `main`）
- **硬體環境：** Windows 11 · NVIDIA GeForce **RTX 5060（8 GB VRAM, Blackwell `sm_120`）** · 16 GB RAM · 本機 **Ollama**（`:11434`）
- **核心底座：** Microsoft **`Phi-4-mini-instruct`（3.8B / MIT 非中國開源授權）**，全面採用 Stage 6 確立的 `--dequantize-nf4` BF16 合併 → 官方 `llama.cpp` `Q8_0` GGUF → 原生 Ollama（`num_ctx=4096` 以維持 LongRoPE `short_factor` 一致性）

---

## 1. Round 1 ～ Round 6 全程演進總覽

本專案在單張 8 GB 消費級顯卡（RTX 5060）上完成 6 輪系統性迭代，從 Round 1 的欠擬合一路演進至 Round 6 的 **多版型平衡 `Phi-4-mini v6 (Q8_0)`**：

| 輪次 / 版本 | 代表模型 Profile | 核心技術突破 | `val10`（舊版型驗證）<br/>Leaf F1 / 均時 | `r2_new`（4 種新船公司版型, N=15）<br/>Leaf F1 / 均時 | `locked_unseen_zim`（100% 未見版型, N=15）<br/>Leaf F1 / 均時 |
|---|---|---|---|---|---|
| **Baseline** | `dg-request-v1-prompt-llama31` | 1-shot Full JSON + `format=schema` | 83.4% / 139.5s *(R3 val10)* | — | — |
| **Round 1 (`v1`)** | `dg-request-v1-lora-qwen3b` | 首版全序列 Loss、`r=8`（診斷出欠擬合與 `rope_theta` 遺失） | 0.0% *(欠擬合)* | — | — |
| **Round 2 (`v2`)** | `dg-request-v1-lora-qwen3b-v2` / `phi4mini-v2` | **Assistant-Only Loss** + `r=16 all-linear` + Windows GQA `repeat_kv` 修正（`eval_loss` 降 35×–52×） | 80.6% *(N=4 R2 val)* | — | — |
| **Round 3 (`v3`)** | `dg-request-v1-lora-phi4mini-v3` → `v3-q8` | **Sparse JSON** 協議 + `--dequantize-nf4` 根治 Merge Drift，**8.2× 加速**至 Ollama `Q8_0` | **91.6%** / 17.2s *(R3 val10)*<br/>71.5% / 22.2s *(R4 RPA val10)* | — | — |
| **Round 4 (`v4`)** | `dg-request-v1-lora-phi4mini-v4-q8` | 全面對齊 Oracle `RPA_FLAG_A` 黃金基準（零汙染標註、UN 包裝碼、杜絕跨行閃點外洩） | 71.6% *(P=92.9% / R=58.2%)* / 15.2s | — | — |
| **Round 5 (`v5`)** | `dg-request-v1-lora-phi4mini-v5-q8` | **Compact `sparse_ref` 協議（輸出 Token 再砍 ~50%）** + C# 自動回填 `quote` + 多品項過採樣 | **92.2%** *(P=95.2% / R=89.4%)* / 12.1s | 21.3% *(6/15 完成)* / 15.9s | 52.9% *(14/15)* / 10.4s |
| **Round 6 (`v6`) 🏆** | **`dg-request-v1-lora-phi4mini-v6-q8`** | **6 大船公司版型平衡訓練（零暴力過採樣）** + `SEGGROUP` 支援 + `ZIM` 永久鎖定未見考卷 | **96.7%** *(P=99.1% / R=94.4%)* / **11.9s** | **96.6%** *(15/15 完成)* / **11.1s** | **65.5%** *(+12.6pp, 0% 誤放行)* / **8.5s** |

> 原始評測報表位置：[`training/reports/dg_request_v1_r6_val10_v5_vs_v6.md`](../../../training/reports/dg_request_v1_r6_val10_v5_vs_v6.md)、[`training/reports/dg_request_v1_r6_r2val_v6.md`](../../../training/reports/dg_request_v1_r6_r2val_v6.md)、[`training/reports/dg_request_v1_r6_zim_unseen_v6.md`](../../../training/reports/dg_request_v1_r6_zim_unseen_v6.md)。

---

## 2. Round 4（`v4`）：對齊正式 Oracle RPA 黃金基準與資料清汙

### 2.1 動機與資料建置（`training/build_r4_rpa_dataset.py`）
- **問題診斷**：Round 3 的 `stage2` 自動標註樣本與正式 Oracle `RPA_table (REQUEST_FLAG='A')` 在欄位規範上存在差異（例如外包裝寫成文字描述而非 UN Packaging Code、空白閃點行誤抓相鄰 `24:`/`25:` 行數字）。
- **關鍵改革**：
  1. **嚴格比對 RPA 黃金基準**：任何品項數（`goods` count）或 UN Number 與 `RPA_FLAG_A` 不符的信件直接剔除，確保訓練集**零靜默標註汙染**。
  2. **來源直抽欄位標準化**：`outerPkgType` 統一對齊 UN 包裝代碼（`3H1`、`5M2`、`1A1`、`31HA1`、`4G`、`TK` 等）；`flashPoint` 僅從閃點行抽取，遇空白/`NIL`/`NA` 嚴格省略；`packingGroup` 穩定從 `II/5H4`、`III/31HA1` 等複合字串切出。
  3. **維持內部轉碼隔離**：船名、航次、港口、櫃型等需公司內部查表的欄位一律保留信件原文（Verbatim）與精確 `blockId + quote`，防止 LLM 幻覺內部代碼。
  4. **Parser 修復**：升級 `parser/document_parser/msg_parser.py` 與 `email_parser.py`，修復 `gb2312` 編碼安全讀取、Outlook HTML 引文歷史過濾與 HTML 表格還原。

### 2.2 訓練設定與評測發現（`qlora_dg_request_rtx5060_phi4mini_v4.yaml`）
- **資料切分**：`splits_dg_request_v1_r4_sparse`（96 筆 train / 22 筆 val；`cutoff_len=4950` 下 90 筆 train + 21 筆 val 完整納入，避免 8 GB VRAM 溢出至 WDDM RAM）。
- **訓練結果**：`r=16, alpha=32, all-linear, lr=2e-4, 4 epochs`，於 Epoch 3 達最佳 `eval_loss = 0.00732`。
- **R4 `val10` 同場 PK 結果**（[`dg_request_v1_r4_val10_pk.md`](../../../training/reports/dg_request_v1_r4_val10_pk.md)）：
  - `v4-q8`：**Precision 飆升至 92.9%**（相對 `v3-q8` 的 73.2% 提升 **+19.7pp**），平均延遲從 `22.2s` 降至 **`15.2s`**，False Auto-Approve 從 `30.0%` 降至 `10.0%`。
  - **暴露瓶頸**：**Recall 僅 58.2%**！原因在於 4–5 品項長信件（5,018–6,022 tokens）因重複輸出冗長 `quote` 超過 `cutoff_len=4950` 被跳過，導致訓練集中多品項信件僅佔 **7.8%**，模型學會了「抽 1 筆就提早收尾」的偏差。

---

## 3. Round 5（`v5`）：Compact `sparse_ref` 協議（輸出減半）與多品項補齊

### 3.1 核心協議突破：`MODE=EVIDENCE_STRICT_SPARSE_REF`
為徹底解決長信件截斷與多品項 Recall 偏低問題，Round 5（`training/build_r5_compact_dataset.py`）重構了輸出協議：

- **LLM 端精簡**：模型不再重複背誦冗長的原文 `quote`，僅輸出 `{"rawValue": "...", "blockId": "E_BODY_B012"}`（跨區塊時輸出 `"blockIds": [...]`），**直接砍掉 ~48%～51% 輸出 Token**！
- **C# 端無損還原**：升級 [`SparseExtractionHydrator.cs`](../../../backend/src/DocExtraction.Application/Services/SparseExtractionHydrator.cs)，在驗證前自動依 `blockId` 從 `DocumentRepresentation` 反查並回填完整原文 `quote`，**100% 保留 Evidence Integrity 驗證與前端 PDF/Email 證據高亮能力**（附完整單元測試 [`SparseExtractionHydratorTests.cs`](../../../backend/tests/DocExtraction.Tests.Unit/Services/SparseExtractionHydratorTests.cs)）。
- **訓練序列全面落入 LongRoPE `short_factor`（≤ 4,096 tokens）**：原本 5,000–6,000 tokens 的 4–5 品項長信件全部壓縮至 `≤ 3,913 tokens`，100% 納入訓練且 8 GB VRAM 峰值僅 ~5.7 GB。
- **多品項過採樣**：對 2 品項（3×）與 3–5 品項（4×）進行確定性過採樣，將訓練集擴充至 122 筆（多品項佔比由 7.8% 提升至 ~32%）。

### 3.2 R5 評測結果與新暴露的泛化瓶頸
- **`val10`（舊版型）大爆發**（[`dg_request_v1_r5_val10_bench.md`](../../../training/reports/dg_request_v1_r5_val10_bench.md)）：
  - **Leaf F1 一舉從 71.6% → 92.2%（+20.6pp）**，Precision **95.2%**、Recall **89.4%**（+31.2pp！），平均耗時再降至 **`12.1s`**。
- **但跨船公司新模板壓力測試暴露短板**：
  - 在 Round 2 新收進來的 4 種未見船公司版型（`r2_new_templates`, N=15）上，`v5-q8` 僅 6/15 完成、**Leaf F1 跌至 21.3%**；
  - 在 100% 未見的 `ZIM_TEMPLATE`（N=15）上，**Leaf F1 為 52.9%**。
  - **診斷**：Round 5 訓練集有 **82.8% 集中在單一 `TSL_TEMPLATE_A`**，且暴力 3×–4× 過採樣加上 4 epochs 造成模型對特定船公司版型過度擬合。

---

## 4. Round 6（`v6`）：6 大版型平衡訓練、確定性防護外掛與跨版型泛化大躍進

### 4.1 多版型平衡資料集（`training/build_r6_multitemplate_dataset.py`）
- **6 大船公司版型平衡納入訓練**（152 筆 100% 不重複真實信件 / 37 筆驗證，**零暴力過採樣**）：
  1. `CARGOSMART_OOCL_COSCO`（OOCL + COSCO，含多品項與 `SEGGROUP`）
  2. `KMTC_TEMPLATE`（含多品項與 `SEGGROUP`）
  3. `IAL_TEMPLATE`（含多品項與 `SEGGROUP`）
  4. `SITC_TEMPLATE_A`（補齊 2–5 品項多品項樣本）
  5. `TSL_TEMPLATE_A`（刻意降採樣，防止單一版型壟斷梯度）
  6. `TSL_TEMPLATE_B`（Round 1 人工驗證黃金標註）
- **永久鎖定未見考卷（Zero-Leakage Hold-out）**：將 **`ZIM_TEMPLATE` 100% 鎖在訓練與驗證集之外**（`locked_unseen_zim_full_gt.jsonl`，N=18 / DB 實測 N=15），作為 `v5` vs `v6` 真正的跨版型泛化考場。
- **訓練超參數調整**（`qlora_dg_request_rtx5060_phi4mini_v6.yaml`）：
  - `cutoff_len=3920`（全數 ≤ 4,096 LongRoPE `short_factor`）、`loss_chunk_size=32`、`num_train_epochs=3.0`（防止 Epoch 4 死背版型）、`r=16, alpha=32, all-linear, lr=2e-4`。

### 4.2 同步落地的平台工程與防呆升級
1. **`DgRequestV1Validator` 領域確定性驗證外掛**（[`DgRequestV1Validator.cs`](../../../backend/src/DocExtraction.Application/Validation/DgRequestV1Validator.cs) + [`DgRequestV1ValidatorTests.cs`](../../../backend/tests/DocExtraction.Tests.Unit/Validation/DgRequestV1ValidatorTests.cs)）：
   - **多品項防漏檢**：比對抽取出的 `goods` 筆數與信件正文 `UN No` / `Proper Shipping Name` 標記數，抓出漏抽即標 Blocking Error 攔進人工覆核。
   - **跨行閃點外洩檢查**：偵測空白 `23: Flashpoint` 誤抓相鄰 `24: Packing Code`（如 `3`/`31`）或 `25: Marine Pollutant`（如 `25`）的異常。
   - **多櫃型防漏檢**：偵測如 `20GP*1 40GP*2` 僅抽出 1 筆貨櫃列之遺漏。
   - 實戰效果：`v5-q8` 在 `val10` 的 False Auto-Approve 由補外掛前的 **60.0%** 驟降至 **10.0%**；`v6-q8` 在 `locked_unseen_zim` 上維持 **0.0% 誤放行**！
2. **Angular 21 `Extraction Results` 與 `Model Compare` 介面升級**：
   - 新增 **多模型並排比較（`⚖ Model Compare`）**、自訂勾選比較模型與 Baseline 模型切換、只看差異列（`Only Diffs`）開關。
   - 新增 **Template 版型篩選、單一／多重必備模型篩選、僅顯示多模型案件（`Multi-Model Only`）** 與明確的 Model Provenance / GT 匯入來源標章。

### 4.3 Round 6 三大考場 `v5` vs `v6` 同場 PK 總成績單

| 評測考卷（Benchmark Split） | 模型 Profile | 完成率 | **Leaf F1 (Norm)** | Leaf P / R (Norm) | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | **平均耗時** |
|---|---|---:|---:|---|---:|---:|---:|---:|
| **1. `val10`（舊版型回歸, N=10）** | `phi4mini-v5-q8` | 10/10 | 92.2% | 95.2% / 89.4% | 97.3% | 88.6% | 10.0% | 13.3s |
| | **`phi4mini-v6-q8` 🏆** | **10/10** | **96.7%** *(+4.5pp)* | **99.1% / 94.4%** | **99.1%** | **93.9%** | 20.0% | **11.9s** |
| **2. `r2_new_templates`（4 新船公司版型, N=15）** | `phi4mini-v5-q8` | 6/15 | 21.3% | 66.7% / 12.7% | 85.6% | 16.3% | 0.0% | 15.9s |
| | **`phi4mini-v6-q8` 🏆** | **15/15** | **96.6%** *(+75.3pp!)* | **97.2% / 96.0%** | **89.9%** | **87.5%** | 6.7% | **11.1s** |
| **3. `locked_unseen_zim`（100% 未見版型, N=15）** | `phi4mini-v5-q8` | 14/15 | 52.9% | 52.7% / 53.0% | 81.9% | 71.8% | 0.0% | 10.4s |
| | **`phi4mini-v6-q8` 🏆** | **14/15** | **65.5%** *(+12.6pp)* | **62.6% / 68.6%** | **87.6%** | **81.8%** | **0.0%** | **8.5s** |

### 關鍵里程碑總結
1. **既有版型不退反進**：加入 4 種全新船公司版型並取消暴力過採樣後，原本的 `val10` 不但沒退步，反而從 `92.2%` 再突破至 **`96.7% Leaf F1`（Precision 高達 99.1%、Evidence Valid 99.1%）**。
2. **多版型全面穩定**：在 4 種新船公司版型上達成 **15/15 完賽、96.6% Leaf F1、均時 11.1 秒**。
3. **跨版型泛化顯著提升且零誤放行**：在 100% 未見過的 `ZIM` 版型上提升 **+12.6pp**（52.9% → 65.5%），且憑藉 C# `DgRequestV1Validator` 守住 **0.0% False Auto-Approve**，所有不確定件皆安全攔入人工覆核佇列形成下一輪資料飛輪。
