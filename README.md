# Document Extraction Platform（異質文件資料擷取平台）

> **線上前端介面（GitHub Pages 一鍵連線本機後端）：**  
> https://brucechen14.github.io/Document-Extraction/?api=https://frbsb2m7-5106.jpe1.devtunnels.ms
>
> - **固定前端網址：** https://brucechen14.github.io/Document-Extraction/
> - **目前 PC 後端 HTTPS Tunnel URL（Microsoft Dev Tunnels，`tidy-dog-vtzp43g.jpe1`）：** `https://frbsb2m7-5106.jpe1.devtunnels.ms`
> - *(註：後端 API、SQLite 資料庫與本機 LLM 模型完全保留於本機 PC，透過 HTTPS Tunnel 安全連線，詳見 [`docs/specs/Model_Extraction_Results_UI_Spec.md`](docs/specs/Model_Extraction_Results_UI_Spec.md)。)*

一套面向航運與物流場景的**可追蹤、可驗證、以證據為核心（Evidence-Based）**全地端文件資料擷取、確定性驗證、人工覆核與領域小模型微調平台。  
系統將非結構化的 PDF（原生／掃描）、Email（`.eml` / `.msg`，含附件拆解與 Outlook 引文過濾）、Word（`.docx`）與圖片，透過結構化解析、本機微調小模型語意擷取（Compact `sparse_ref` 協議）、C# 確定性規則驗證、Angular 21 人工覆核與多模型對比工作台、Transactional Outbox 與資料飛輪，安全轉換為可寫入企業系統的標準化關聯資料。

- **V1（已完成 Phase 1～7）**：端到端 `SI_V1` 擷取、證據驗真、人工覆核 UI、Outbox 派送與品質指標儀表板（含 95% Wilson CI 抽樣稽核）。
- **V2（已完成 Phase V2-1 ～ V2-6 / Round 6 `v6`）**：全面升級為 **Domain-native AI 平台**——已落地 `Task Registry` / `Model Registry`、**DDL 自動導入生成器**、4 大隔離文件 Schema Pack（`SI_V1`、`OOG_V1`、`DG_BOOKING_V1`、`DG_REQUEST_V1` 正式 5 張 RPA 表）、`.docx`/`.msg` 解析、單案件自動分類、Table-Driven 多模型比較 UI，以及在單張 **RTX 5060 8 GB VRAM** 完成 6 輪 QLoRA 特化演進的 **`Phi-4-mini v6 (Q8_0)`（MIT 非中國開源，舊版型 96.7% Leaf F1 / 4 新船公司版型 96.6% Leaf F1 / 未見 ZIM +12.6pp / 單案 11.1–11.9 秒）**。

---

## 目前系統能力與 V2-6 (`v6`) 里程碑成果

### 1. 已完成之平台能力一覽
* **多格式結構化解析（`DocumentRepresentation`）**：支援原生／掃描 PDF（PyMuPDF + PaddleOCR 3.3.2）、`.eml`、`.msg`（含 `gb2312` 安全編碼、HTML 表格還原與 Outlook 歷史引文剝除）、`.docx` 與圖片，保留 Block ID、閱讀順序、正規化 BBox 與表格行列座標。
* **四套完全隔離之業務 Schema Pack**：`SI_V1`、`OOG_V1`、`DG_BOOKING_V1`、`DG_REQUEST_V1`（正式 5 張關聯表：`HEADER` / `VOYAGE` / `CONTAINER` / `GOODS` / `SEGGROUP`），支援餵入 `CREATE TABLE` DDL 自動產出草稿 `spec.json` 與通用冪等 DB Table Writer（`HEADER_PK` + `projection_links`）。
* **Compact `sparse_ref` 證據協議（輸出 Token 減半、證據零減損）**：微調模型僅輸出非空欄位之 `rawValue` 與 `blockId` / `blockIds`（較完整輸出減少 ~50% Token），由 C# [`SparseExtractionHydrator`](backend/src/DocExtraction.Application/Services/SparseExtractionHydrator.cs) 自動從 `DocumentRepresentation` 反查並回填原文 `quote`，維持 100% 證據完整性驗證與前端高亮。
* **理解與裁決分離 + 領域確定性防護外掛**：LLM 僅抽取原文值；C# Deterministic Validator 負責格式正規化（UN/LOCODE、ISO 6346、UN 包裝碼）、證據驗真與自動放行裁決，並內建 [`DgRequestV1Validator`](backend/src/DocExtraction.Application/Validation/DgRequestV1Validator.cs) 攔截多品項漏抽、多櫃型漏抽與跨行閃點外洩。
* **多模型比較與人工覆核工作台（Angular 21）**：
  * **Extraction Results & `⚖ Model Compare`（`#/results`）**：依 SQLite 真實 DDL 欄位動態呈現 Model Draft / Final / Projected DB / Live Dry-Run，支援自訂勾選多模型並排比較、Baseline 切換、只看差異列、版型與必備模型多重篩選、CSV/JSON 匯出與一鍵證據高亮。
  * **Review Console（`#/reviews`）**：雙獨立捲軸檢視器、PDF.js BBox / Email Block 高亮、欄位級稽核紀錄（不覆寫原始 `DraftJson`）、低信心案件重新分類（`SKIPPED` / `Reclassify`）。
  * **Metrics & Quality Dashboard（`#/metrics`）**：依 Schema 分開統計 Exact Match、Evidence 合法率與 95% Wilson CI 抽檢。
* **單卡 8 GB VRAM 全套 QLoRA 訓練與高速推論管線（`training/`）**：
  * 攻克 Windows RTX 5060 (`sm_120`) QLoRA 記憶體與速度瓶頸（Assistant-Only Loss、Chunked `lm_head` CE、BF16 Embeddings、Windows GQA `repeat_kv` 修正）。
  * 根治 **QLoRA NF4-to-FP16 Merge Drift**（`merge_lora.py --dequantize-nf4` → 官方 `llama.cpp` `Q8_0` GGUF → 原生 Ollama `:11434`，**8.2× 加速**且零獨立 PyTorch Server 依賴）。

### 2. `DG_REQUEST_V1` Round 1 ～ Round 6 模型特化演進成績單

| 輪次 / 版本 | 模型 Profile（底座） | 關鍵改進 | `val10`（舊版型, N=10）<br/>Leaf F1 / 均時 | `r2_new`（4 新船公司版型, N=15）<br/>Leaf F1 / 均時 | `locked_unseen_zim`（100% 未見, N=15）<br/>Leaf F1 / 誤放行 / 均時 |
|---|---|---|---|---|---|
| **Baseline** | `dg-request-v1-prompt-llama31` (`llama3.1` 8B) | 1-shot Prompt + `format=schema` | 83.4% / 139.5s *(R3 val)* | — | — |
| **Round 1–2** | `qwen3b-v2` / `phi4mini-v2` | Assistant-Only Loss + `r=16 all-linear` + GQA 修正（`eval_loss` 降 35×–52×） | 80.6% *(R2 val)* | — | — |
| **Round 3 (`v3-q8`)** | `dg-request-v1-lora-phi4mini-v3-q8` (`Phi-4-mini` 3.8B) | Sparse JSON + `--dequantize-nf4` 合併 → Ollama `Q8_0`（**8.2× 加速**） | **91.6%** / 17.2s *(R3 val)* | — | — |
| **Round 4 (`v4-q8`)** | `dg-request-v1-lora-phi4mini-v4-q8` | 對齊正式 Oracle `RPA_FLAG_A` 黃金基準（零汙染標註、UN 包裝碼） | 71.6% *(P=92.9%)* / 15.2s | — | — |
| **Round 5 (`v5-q8`)** | `dg-request-v1-lora-phi4mini-v5-q8` | **Compact `sparse_ref`（輸出 Token -50%）** + C# 自動回填 + 多品項過採樣 | **92.2%** / 12.1s | 21.3% *(6/15)* / 15.9s | 52.9% / 0.0% / 10.4s |
| **Round 6 (`v6-q8`) 🏆** | **`dg-request-v1-lora-phi4mini-v6-q8`** (`Phi-4-mini` 3.8B · **MIT**) | **6 大船公司版型平衡訓練（零暴力過採樣）** + `SEGGROUP` + `DgRequestV1Validator` | **96.7%** *(P=99.1% / R=94.4%)* / **11.9s** | **96.6%** *(15/15)* / **11.1s** | **65.5%** *(+12.6pp)* / **0.0%** / **8.5s** |

> 完整實驗紀錄與逐案分析請見：[Round 1–2 實驗紀錄](docs/reports/dg_request_v1/round1_2_experiment_log.md)、[Round 3 Stage 5 PK](docs/reports/dg_request_v1/round3/stage_5_benchmark_pk.md)、[Round 3 Stage 6 加速報告](docs/reports/dg_request_v1/round3/stage_6_phi4_acceleration.md)、**[Round 4–6 (`v4`→`v6`) 里程碑報告](docs/reports/dg_request_v1/round4_6_milestone_log.md)**。

---

## 核心設計原則

1. **保留結構的 `DocumentRepresentation`**：解析器保留 Block ID、閱讀順序、正規化 Bounding Box、表格行列座標與 Email 父子附件關聯，而不只輸出純文字。
2. **Evidence-Based Extraction（每個欄位皆須附證據）**：模型針對每個非空欄位回傳原始文字（`rawValue`）與來源引用（`blockId` / `blockIds`，由 C# Hydrator 回填原文 `quote` 並補齊四態 `PRESENT` / `NOT_FOUND` / `UNREADABLE` / `AMBIGUOUS`）。
3. **理解與裁決分離**：本機純文字小模型僅負責理解與抽取原始字串；C# Deterministic Validator 與領域外掛（`SiV1Validator`、`DgRequestV1Validator`）是格式正規化、證據完整性檢查與自動放行的唯一裁決者。
4. **Human-in-the-Loop 覆核工作台**：任何未通過確定性驗證的文件會自動進入人工覆核佇列，覆核人員可在原始 PDF / Email / DOCX 旁點擊欄位高亮證據、手動修正並保留完整欄位級稽核紀錄（不覆寫原始 `DraftJson`）。
5. **內建資料飛輪與嚴格分組考場**：完整留存原始檔、`DerivedText`、`DraftJson`、`VerifiedExtractionJson`、`ReviewAudit` 與 `model_extraction_runs`，搭配版型分組 Locked Benchmark（零洩漏未見船公司版型如 `ZIM`）驅動多輪 QLoRA 持續演進。

---

## 系統架構總覽

```mermaid
flowchart LR
    Src["PDF / 掃描檔 / .eml / .msg<br/>.docx / 圖片"] --> API["C# .NET 8 Domain-native Core<br/>Task & Model Registry + SQLite (WAL)"]
    API --> Parser["Python Document Parser<br/>PyMuPDF + PaddleOCR + python-docx + extract-msg"]
    Parser --> Repr["DocumentRepresentation JSON<br/>(Block ID / BBox / Table Row-Col)"]
    Repr --> LLM["Local Ollama LLM<br/>(Phi-4-mini v6 Q8_0 · sparse_ref<br/>或 Prompt Baseline)"]
    LLM --> Hydrator["C# SparseExtractionHydrator<br/>依 blockId 自動回填 quote 與完整 Schema"]
    Hydrator --> Val["C# Deterministic Validator<br/>共用證據檢查 + 宣告式規則 + 領域外掛"]
    Val -->|"通過"| Outbox["Transactional Outbox<br/>File / HTTP / Generic DB Table Writer"]
    Val -->|"異常或低信心"| UI["Angular 21 Console (GitHub Pages)<br/>Review 高亮 + Model Compare + Live Dry-Run"]
    UI -->|"人工核准 + Re-Validate"| Outbox
    API --> Flywheel["Flywheel & Benchmark Suite<br/>Grouped Split + RTX 5060 QLoRA + NF4 Merge"]
```

---

## 技術棧

| 層級 | 技術與版本 | 職責 |
|---|---|---|
| **Backend / Orchestrator** | C# / .NET 8.0 LTS (ASP.NET Core + EF Core) | Domain Core（Task/Model/Schema Registry）、DDL 導入生成器、Sparse Hydrator、確定性驗證與領域外掛、Outbox 通用 DB Table Writer、品質指標 API |
| **Document Parser** | Python 3.12 + PyMuPDF + PaddleOCR 3.3.2 + `python-docx` + `extract-msg` + Pydantic | 原生/掃描 PDF 解析、品質評估與自動 OCR Fallback、表格還原、Email `.eml`/`.msg`（含 HTML 表格與引文過濾）與 `.docx` 結構拆解 |
| **Local LLM Inference** | Ollama（`dg-request-phi4-mini:v6-q8` 推薦、`v5-q8`、`v4-q8`、`v3-q8`、`qwen2.5-3b:v3`、`llama3.1:latest`） | 本機結構化 JSON 抽取（`Phi-4-mini v6 Q8_0` 達 **96.7% val10 / 96.6% 新版型 / 11.1–11.9s**，佔用 ~4.7 GB VRAM） |
| **Training & Benchmark** | Python 3.12 + PyTorch 2.11 (`cu128`) + `transformers` + `peft` + `bitsandbytes` + `llama.cpp` | RTX 5060 8 GB QLoRA 微調、Grouped Split 資料集建置、NF4 反量化無損合併與自動化多模型 Benchmark Harness |
| **Frontend Console** | Angular 21 + PDF.js（可靜態發佈至 GitHub Pages） | Table-Driven 結果檢視、`⚖ Model Compare` 多模型對比與篩選、Live Dry-Run、Review Queue 證據高亮、Metrics Dashboard |
| **Database** | SQLite 3 (WAL mode) | 控制面資料持久化（`documents`, `task_executions`, `model_extraction_runs`, `projection_links`, `review_audit`, `outbox_messages`）與各 Schema 獨立業務表 |

---

## 專案目錄結構

```text
.
├── backend/                     # .NET 8 解決方案 (DocExtraction.sln)
│   ├── src/
│   │   ├── DocExtraction.Api/            # REST API、Outbox BackgroundService、CORS/PNA Middleware
│   │   ├── DocExtraction.Application/    # DomainCore、DDL Onboarding、SparseExtractionHydrator、Validator/領域外掛、Results View
│   │   ├── DocExtraction.Domain/         # 領域實體、狀態機 (含 SKIPPED/Reclassify)
│   │   └── DocExtraction.Infrastructure/ # SQLite Persistence、冪等升級、Ollama Client、Python Parser Client、Generic DB Writer
│   └── tests/
│       ├── DocExtraction.Tests.Unit/
│       └── DocExtraction.Tests.Integration/
├── parser/                      # Python 文件解析 CLI 與單元測試
│   ├── document_parser/         # pdf_parser, email_parser, msg_parser, docx_parser, ocr_adapter, table_detector, quality
│   ├── schemas/                 # DocumentRepresentation Pydantic 模型
│   └── tests/                   # 單元測試與多格式合成檔案生成器
├── frontend/                    # Angular 21 Console (Extraction Results / Model Compare / Review / Metrics)
├── config/                      # 版本化 Schema Packs (si_v1, oog_v1, dg_booking_v1, dg_request_v1)、Model & Task Registry、Master Data
├── training/                    # 資料飛輪匯出、R1–R6 資料集建置、RTX 5060 QLoRA 訓練/合併腳本、Benchmark Harness 與評測報表
├── scripts/                     # 維運與發佈腳本（含 GitHub Pages 一鍵發佈 publish-gh-pages.ps1）
├── tests/fixtures/              # 測試用 PDF（原生／掃描）、Email 與 Word 樣本
├── docs/                        # V1 & V2 系統規格書、開發計畫、維運手冊與 Round 1–6 實驗報告
└── .env.example                 # 環境變數設定範本
```

---

## 快速開始（Quick Start）

> 完整環境盤點與維運排錯請參考 [`docs/ops/ENVIRONMENT.md`](docs/ops/ENVIRONMENT.md) 與 [`docs/ops/DEPLOYMENT_AND_OPERATIONS.md`](docs/ops/DEPLOYMENT_AND_OPERATIONS.md)。

### 1. 前置需求
- **.NET 8 SDK**（LTS）
- **Python 3.12**（含 `PyMuPDF`、`PaddlePaddle 3.0`、`PaddleOCR 3.3.2`、`python-docx`、`extract-msg`、`Pydantic 2`）
- **Ollama**（已拉取或匯入本機模型，例如 `dg-request-phi4-mini:v6-q8`、`llama3.1:latest`，預設監聽 `http://localhost:11434`）
- **Node.js 22+** 與 **npm**（Angular 21；若僅透過 GitHub Pages 連線本機後端可免啟動前端）

### 2. 確認本機 Ollama 就緒
```powershell
ollama list
```

### 3. 啟動 C# Backend API（含 SQLite 冪等初始化與 Outbox Dispatcher）
```powershell
cd backend/src/DocExtraction.Api
dotnet run --urls "http://127.0.0.1:5106"
```
- Swagger UI：`http://127.0.0.1:5106/swagger/index.html`
- Health Check：`GET http://127.0.0.1:5106/api/health`

### 4. 啟動 Angular 21 前端介面（或直接使用 GitHub Pages）
```powershell
cd frontend
npm install
npm start
```
- **Extraction Results & `⚖ Model Compare`**：`http://localhost:4200/#/results`（GitHub Pages：`https://brucechen14.github.io/Document-Extraction/`）
- **Documents（上傳、自動分類與單步執行）**：`http://localhost:4200/#/documents`
- **Review Queue（人工覆核佇列與證據高亮）**：`http://localhost:4200/#/reviews`
- **Metrics Dashboard（品質指標與 95% Wilson CI 抽檢）**：`http://localhost:4200/#/metrics`

---

## 執行測試

```powershell
# 1. Python Parser 單元測試（含 PDF / OCR / Email / MSG / DOCX）
$env:PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK="True"
$env:DISABLE_MODEL_SOURCE_CHECK="True"
python -m unittest discover -s "parser/tests" -p "test_*.py" -v

# 2. C# 單元測試（含 SparseExtractionHydrator 與 DgRequestV1Validator）
dotnet test backend/tests/DocExtraction.Tests.Unit/DocExtraction.Tests.Unit.csproj -c Release

# 3. C# 整合與多類型隔離回歸測試
dotnet test backend/tests/DocExtraction.Tests.Integration/DocExtraction.Tests.Integration.csproj -c Release

# 4. Angular 建置與測試
cd frontend
npm run build
npm test -- --watch=false
```

---

## V1 → V2 演進總覽（Phase V2-1 ～ V2-6 均已完成）

| 階段 | 主題 | 狀態 | 核心交付 |
|---|---|---|---|
| **V1 (Phase 1–7)** | `SI_V1` 端到端閉環 | ✅ 已完成 | PDF/Email 解析、證據驗真、覆核 UI、Outbox、Wilson CI 指標 |
| **V2-1** | Domain-native Core & Model Registry | ✅ 已完成 | `ITaskRegistry`/`ITaskRuntime`（支援 `dryRun`）、`Model Registry`（`prompt` ↔ `finetuned`）、SQLite 冪等升級 |
| **V2-2** | Spec 驅動引擎與通用 DB Writer | ✅ 已完成 | `spec.json` 隔離架構、共用驗證 + 內建規則積木、`GenericTableProjectionHandler`（`HEADER_PK` + `projection_links`）、動態覆核 UI |
| **V2-3** | DDL 導入生成器與多格式分類 | ✅ 已完成 | `POST /api/schemas/draft-from-ddl`、`.docx`/`.msg` 解析、`shipping.document.classify`、`SKIPPED`/Reclassify 狀態轉移、Structured Block Viewer |
| **V2-4** | 多類型隔離實戰演練 | ✅ 已完成 | `SI_V1`、`OOG_V1`、`DG_BOOKING_V1` 並存隔離寫入各自專屬 DB Table 與隔離回歸測試 |
| **V2-5** | Benchmark 考場與資料飛輪 | ✅ 已完成 | ChatML Dataset Exporter、Grouped Split（防版型洩漏）、多模型 Benchmark Harness |
| **V2-6 (R1–R6 `v6`)** | 正式 `DG_REQUEST_V1` 接軌與 QLoRA 特化 | ✅ 已完成 | 5 張正式 RPA 表落地、Compact `sparse_ref` 協議、`DgRequestV1Validator`、多模型對比 UI、`Phi-4-mini v6 (Q8_0)` **96.7% val10 / 96.6% 新版型 / 11.1–11.9s** |

---

## 文件索引（`docs/`）

### 系統與研究規格（`docs/specs/`）
- [V1 詳細實作規格](docs/specs/Document_Extraction_V1_Implementation_Spec.md)
- [Domain-native AI Core 規格書](docs/specs/Domain_Native_AI_Core_Spec.md)
- [文件擷取系統 V2 規格書（DDL 導入與隔離架構）](docs/specs/Document_Extraction_V2_Spec.md)
- [領域模型特化研究規格書（Benchmark / QLoRA）](docs/specs/Domain_Model_Research_Spec.md)
- [模型擷取結果檢視介面規格與部署手冊（Table-Driven UI + Model Compare + GitHub Pages）](docs/specs/Model_Extraction_Results_UI_Spec.md)

### 實作與訓練計畫（`docs/plans/`）
- [V1 實作開發計畫](docs/plans/IMPLEMENTATION_PLAN.md)
- [V2 分階段實作開發計畫（含 Phase V2-1～V2-6 完成狀態）](docs/plans/V2_IMPLEMENTATION_PLAN.md)
- [V2-6 Round 3 雙模型 QLoRA 訓練計畫](docs/plans/V2_6_ROUND3_TRAINING_PLAN.md)

### 環境、盤點與維運手冊（`docs/ops/`）
- [專案現況盤點報告](docs/ops/PROJECT_DISCOVERY.md)
- [本機開發環境盤點](docs/ops/ENVIRONMENT.md)
- [部署與維運操作手冊](docs/ops/DEPLOYMENT_AND_OPERATIONS.md)
- [待業務與技術確認清單](docs/ops/OPEN_QUESTIONS.md)

### 訓練與測試報告（`docs/reports/`）
- [DG Request V1 — Round 1–2 QLoRA 實驗紀錄](docs/reports/dg_request_v1/round1_2_experiment_log.md)
- [DG Request V1 — Round 3 Stage 5 三模型 PK 成績單](docs/reports/dg_request_v1/round3/stage_5_benchmark_pk.md)
- [DG Request V1 — Round 3 Stage 6 推論 8.2× 加速與 NF4 Merge Drift 根治](docs/reports/dg_request_v1/round3/stage_6_phi4_acceleration.md)
- **[DG Request V1 — Round 4–6 (`v4` → `v5` → `v6`) 演進與多版型泛化里程碑報告](docs/reports/dg_request_v1/round4_6_milestone_log.md)**
