# 領域模型特化研究規格書（Domain_Model_Research_Spec.md）

> **文件用途：** 定義航運物流文件 AI 從「Prompt-driven 通用模型」演進至「**低 Prompt 依賴、具備領域任務能力之特化模型（SFT / QLoRA）**」的資料規範、Benchmark 設計、實驗變因控制、泛化驗收與版本迭代流程。  
> **版本：** V2.0-Draft  
> **日期：** 2026-12-06  
> **關聯文件：**
> - Domain-native Core 規格：`docs/specs/Domain_Native_AI_Core_Spec.md`
> - V2 文件擷取引擎規格：`docs/specs/Document_Extraction_V2_Spec.md`
> - V2 分階段開發計畫：`docs/plans/V2_IMPLEMENTATION_PLAN.md`

---

## 1. 研究核心假說與目標

本規格旨在透過**嚴謹、可重現的量化實驗**，回答以下核心研究問題：

> **核心問題：** 經過航運物流領域資料（SI / DG / OOG 等）微調的 7B/8B 開源模型，在**移除長篇 System Prompt 與 Few-shot 範例（`inferenceMode = finetuned`, `promptMode = minimal`, `useFewShot = false`）**的前提下，於**未曾見過的客戶／船公司版型（Out-of-Template Generalization）**上，是否能達到或超越「通用 7B/8B 模型 + 完整 Prompt + 3-shot」的準確率、證據完整率與推論效率？

### 1.1 研究成功指標（Go / No-Go Criteria）

特化模型若要取代 Prompt-driven 模型成為生產預設 Profile，須在**固定 Hold-out Benchmark** 上同時滿足：

1. **文件級完全一致率（Document Exact Match）** ≥ 基準 Prompt 模型（且 95% Wilson CI 下界不顯著落後）。
2. **Evidence 合法率（Block ID 存在 + Verbatim Quote 命中 + Row Alignment）** ≥ 98%。
3. **誤自動放行率（False Auto-Approval Rate）** ≤ 基準模型（核心安全底線：寧可送人工覆核，不可幻覺放行）。
4. **Input Token 數下降** ≥ 50%，**平均推論耗時下降** ≥ 30%。
5. **跨任務無災難性遺忘**：加入 `DG_BOOKING_V1` / `OOG_V1` 訓練後，`SI_V1` 測試集表現退步幅度 ≤ 1.0 個百分點。

---

## 2. 資料飛輪與標準訓練資料格式

### 2.1 資料來源分級

| 級別 | 來源 | 用途 | 限制 |
|---|---|---|---|
| **Tier 1（黃金真實資料）** | 系統實際收件 → 經 Review UI 人工核准（`HUMAN_APPROVED`）或抽樣覆核確認無誤之 `AUTO_APPROVED` 紀錄 | 最終訓練集 & 正式 Hold-out Benchmark | 必備，需做敏感客戶個資去識別化（若上雲端訓練） |
| **Tier 2（模型錯題樣本）** | `DraftJson` 與 `VerifiedExtractionJson` 有差異、且具 `ReviewAudit` 紀錄之案件 | 困難樣本加權採樣（Hard Example Mining）與未來 DPO 偏好對（Chosen = Verified, Rejected = Draft） | 優先補齊高錯誤率欄位與版型 |
| **Tier 3（冷啟動合成資料）** | 程式化範本生成器（`generate_fixtures.py`）或強模型蒸餾產生之變體文件 | **僅限 V2-4 / V2-5 流程演練與冷啟動初期擴增版型多樣性** | **嚴禁**拿合成資料當作最終模型上線驗收的唯一考卷 |

### 2.2 資料庫必存欄位（為何不能只存 `FinalJson`？）

- `documents.final_json` 已經過 C# 正規化（例如 `18,500 KGS` → `18500.0`，`KAOHSIUNG` → `TWKHH`），且結構與 LLM 輸出契約不同。
- 特化模型必須學習的目標仍是 **「原始字串 + 四態 Status（`PRESENT`/`NOT_FOUND`/`UNREADABLE`/`AMBIGUOUS`）+ 精準 `blockId`/`quote` 證據」**，把正規化繼續留給 C# 確定性層。
- 因此 V2-1 於 `documents` 表新增 `verified_extraction_json`，確保每筆核准文件都能直接匯出為標準監督學習樣本 `(DerivedText → VerifiedExtractionJson)`。

### 2.3 標準 JSONL 匯出格式（ChatML / ShareGPT 相容）

資料匯出器（Dataset Exporter）輸出統一 JSONL，每筆資料攜帶完整元資料供切分與追蹤：

```json
{
  "sample_id": "DOC-20261206-A1B2C3D4",
  "task_id": "shipping.document.extract",
  "target_schema": "DG_BOOKING_V1",
  "schema_version": "1.0",
  "source_type": "DOCX",
  "template_group": "CARRIER_X_DG_FORM_A",
  "was_human_corrected": true,
  "corrected_fields": ["dgItems.items[0].flashPoint"],
  "messages": [
    {
      "role": "system",
      "content": "TASK=EXTRACT SCHEMA=DG_BOOKING_V1 VERSION=1.0 MODE=EVIDENCE_STRICT"
    },
    {
      "role": "user",
      "content": "<TARGET_DOCUMENT>\n[TARGET:W_B001] DANGEROUS GOODS DECLARATION...\n</TARGET_DOCUMENT>"
    },
    {
      "role": "assistant",
      "content": "{ \"schema\": \"DG_BOOKING_V1\", \"schemaVersion\": \"1.0\", ... }"
    }
  ]
}
```

> **防 Train-Serve Skew 規範：** 上述 `system` 標頭必須與 C# `PromptAssemblyService` 在 `promptMode = "minimal"` 時使用的 `BuildMinimalSystemHeader(taskId, targetSchema, schemaVersion)` 產出字元級完全一致（含空白與大小寫），不可各自維護兩套字串。

---

## 3. Benchmark Dataset 設計規範（防止範本洩漏）

### 3.1 強制依版型／客戶分組切分（Grouped Split）

航運文件最大的評測陷阱是 **Template Leakage（版型洩漏）**：如果同一家船公司的 SI 表格同時出現在訓練集與測試集，模型只是背誦版型位置，分數會虛高但遇到新客戶就崩潰。

切分規則如下：
- 每份進入資料集的文件必須標註 `template_group`（例如 `<客戶或船公司代號>_<文件類型>_<版型編號>`）。
- 切分必須以 `template_group` 為單位執行 **Group Split**：
  - **Train Set（~70%）**：涵蓋多數版型，用於微調。
  - **Validation Set（~15%）**：獨立版型，用於早停（Early Stopping）與超參數挑選。
  - **Locked Test Benchmark（~15%，至少獨立 3～5 種未見過版型）**：**永久鎖定，嚴禁進入任何訓練或 Few-shot 範例選擇**。
- 同時必須包含以下**邊界考題（至少佔 15%～20%）**：
  - 缺必填或選填欄位的真實文件（測試 `NOT_FOUND` 不得瞎編）
  - 模糊／掃描遮蓋／衝突欄位文件（測試 `UNREADABLE` / `AMBIGUOUS` 誠實回報）
  - 多頁與多列子表（多貨櫃 SI、多危險品項 DG、多超限貨 OOG）
  - 含歷史轉寄回覆串的 Email（測試模型不得從 Quoted History 誤抓舊資料）。

---

## 4. 實驗矩陣與比較基準

所有模型比較必須使用**同一份 Locked Test Benchmark** 與**同一個 C# `DeterministicValidator` + `MetricsService` 評分引擎**，並透過 `POST /api/tasks/{taskId}/execute` 的 **`dryRun: true` 無狀態模式**執行（不改寫 `documents` 狀態機、不觸發 Outbox 寫業務 Table），確保多組模型可在完全相同條件下重複評測：

| 實驗組別 | Base Model | `inferenceMode` | `useFewShot` | 研究目的 |
|---|---|---|---|---|
| **Baseline-1** | `llama3.1:latest` (8B) | `prompt` (`full`) | `true` (3-shot) | V1 現行基準線 |
| **Baseline-2** | `llama3.1:latest` (8B) | `prompt` (`zero_shot`) | `false` | 量化移除 Few-shot 後通用模型掉分幅度 |
| **Baseline-3** | `qwen2.5-coder:7b` | `prompt` (`full`) | `true` (3-shot) | 驗證 Coder 模型在領域語意理解 vs JSON 合法性的實際差異（避免誤把 JSON 格式能力當領域能力） |
| **Baseline-4** | `qwen2.5:7b-instruct` | `prompt` (`full`) | `true` (3-shot) | 通用 Instruct 強基線（作為 QLoRA 主要微調基底候選） |
| **Exp-1 (Single-Task LoRA)** | `Qwen2.5-7B` + SI LoRA | `finetuned` (`minimal`) | `false` | 單一任務去 Prompt 化極限測試 |
| **Exp-2 (Multi-Task LoRA)** | `Qwen2.5-7B` + SI/DG/OOG + Classify LoRA | `finetuned` (`minimal`) | `false` | **主力目標**：驗證單一特化模型兼顧多文件分類＋抽取與正向遷移效果 |

---

## 5. 微調與部署管線（`training/` 獨立目錄）

訓練環境與線上推論解耦，獨立置於專案根目錄下的 `training/`（不汙染 C# 正式執行環境）：

```text
training/
  export_dataset.py          # 從 SQLite / API 匯出標準 JSONL 與 Grouped Split 報表
  run_benchmark.py           # 針對 Model Registry 多個 Profile 執行固定考卷並產出比較表
  configs/
    qlora_multitask_v1.yaml  # QLoRA 訓練超參數設定（Unsloth / LLaMA-Factory 相容）
  modelfiles/
    shipping_doc_v1.Modelfile # 將量化後 GGUF 匯入本機 Ollama
  reports/                   # 各版實驗評測報告（Markdown / JSON）
```

### 5.1 建議訓練與發版閉環

1. **冷啟動收集**：每類文件先以 `prompt` 模式 + Review UI 累積真實黃金樣本（目標每類先達 **150～300 筆多樣版型**；若初期不足，可用強模型蒸餾輔助，但必經人工審查）。
2. **離線 QLoRA 訓練**：使用 4-bit QLoRA（Rank `r = 16` 或 `32`，`target_modules = all-linear`，`lr = 1e-4 ~ 2e-4`，嚴格監控 Validation Loss 防止過擬合）。
3. **匯出與註冊**：Merge Adapter → 轉 GGUF（`Q4_K_M` 或 `Q8_0`）→ `ollama create shipping-doc-extractor:v1` → 在 `config/models/model_registry.json` 註冊為 `CANDIDATE`。
4. **Benchmark 驗收**：執行 `run_benchmark.py` 對比既有 `ACTIVE` Profile，確認符合第 1.1 節 5 項指標。
5. **漸進切版**：將 `model_registry.json` 中對應 Task/Schema 切換至新 Profile，並保留舊版 Profile 隨時可一鍵回退。

---

## 6. 錯誤歸因分析維度（比盲目加資料更重要）

每次 Benchmark 或定期稽核，須將錯誤拆成四類歸因，指導下一輪優化方向：

1. **Parser / OCR 錯誤**：原始文字根本讀錯或表格切錯 → 改進 Python Parser / OCR，**微調 LLM 救不了**。
2. **Schema / 證據格式錯誤**：缺欄位、`quote` 與原 block 不符、跨列錯位 → **微調 SFT 最有效**。
3. **領域語意誤解**：例如把 Consignee 與 Notify Party 搞混、把 Net Weight 當 Gross Weight、沒認出 OOG 超高寫法 → 透過 **錯題加權 SFT + 補齊該類負樣本** 改善。
4. **規則／主檔缺失**：模型抽對原始字串，但 Master Data 查無該港口或規則過嚴 → 更新 `config/master_data/` 或 `rules.json`，不需重訓模型。
