# Document Extraction Platform（異質文件資料擷取平台）

> **線上前端介面（GitHub Pages 一鍵連線本機後端）：**  
> https://brucechen14.github.io/Document-Extraction/?api=https://unmultiplicable-kelsey-unclearable.ngrok-free.dev
>
> - **固定前端網址：** https://brucechen14.github.io/Document-Extraction/
> - **目前 PC 後端 HTTPS Tunnel URL（ngrok，前端已自動帶 `ngrok-skip-browser-warning` 標頭）：** `https://unmultiplicable-kelsey-unclearable.ngrok-free.dev`
> - *(註：Cloudflare `trycloudflare.com` 今日發生 DNS 異常降級，改以 ngrok 提供穩定 HTTPS 通道；後端 API、SQLite 資料庫與 LLM 模型保留於本機 PC，詳見 [`docs/specs/Model_Extraction_Results_UI_Spec.md`](docs/specs/Model_Extraction_Results_UI_Spec.md)。)*

一套面向航運與物流場景的**可追蹤、可驗證、以證據為核心（Evidence-Based）**文件資料擷取與覆核平台。  
系統將非結構化的 PDF（原生／掃描）、Email（含附件）與圖片，透過結構化解析、本機 LLM 語意擷取、C# 確定性規則驗證、人工覆核工作台與 Transactional Outbox，安全轉換為可寫入企業系統的標準化資料。

- **V1（已完成 Phase 1～7）**：端到端 `SI_V1`（Shipping Instruction）擷取、證據驗真、人工覆核 UI、Outbox 派送與品質指標儀表板（含 95% Wilson CI 抽樣稽核）。
- **V2（規劃中）**：升級為 **Domain-native AI 平台**——支援餵入既有業務 Table DDL 導入新文件類型（`SI`、`OOG`、`DG Booking` 等且彼此完全隔離）、多格式解析（`.docx` / `.msg`）、統一 Task/Model Registry，並建立固定 Benchmark 與 QLoRA 領域特化模型研究管線。

---

## 核心設計原則

1. **保留結構的 `DocumentRepresentation`**：解析器保留 Block ID、閱讀順序、正規化 Bounding Box、表格行列座標與 Email 父子附件關聯，而不只輸出純文字。
2. **Evidence-Based Extraction（每個欄位皆須附證據）**：模型針對每個非空欄位回傳原始文字（`rawValue`）、四態狀態（`PRESENT` / `NOT_FOUND` / `UNREADABLE` / `AMBIGUOUS`）與原文引用（`blockId` + `quote`）。
3. **理解與裁決分離**：LLM 僅負責理解與抽取原始字串；C# Deterministic Validator 是格式正規化（如 UN/LOCODE、ISO 6346 貨櫃檢核碼、重量單位換算）、證據完整性檢查與自動放行的唯一裁決者。
4. **Human-in-the-Loop 覆核工作台**：任何未通過確定性驗證的文件會自動進入人工覆核佇列，覆核人員可在原始 PDF / Email 旁點擊欄位高亮證據、手動修正並保留完整欄位級稽核紀錄（不覆寫原始 `DraftJson`）。
5. **內建資料飛輪**：完整留存原始檔、`DerivedText`、`DraftJson`、`ReviewAudit`、模型版本與最終核准結果，為後續 Benchmark 與領域模型微調累積高品質資料。

---

## 系統架構總覽

```mermaid
flowchart LR
    Src["PDF / 掃描檔 / Email / 圖片<br/>(V2 擴充 .docx / .msg)"] --> API["C# .NET 8 Orchestrator API<br/>狀態機 + SQLite (WAL)"]
    API --> Parser["Python Document Parser<br/>PyMuPDF + PaddleOCR 3.3.2"]
    Parser --> Repr["DocumentRepresentation JSON<br/>(Block ID / BBox / Table Row-Col)"]
    Repr --> LLM["Local Ollama LLM<br/>(llama3.1 / qwen2.5)"]
    LLM --> Val["C# Deterministic Validator<br/>Schema / Evidence / Master Data / Rules"]
    Val -->|"通過"| Outbox["Transactional Outbox<br/>File / HTTP / (V2) DB Table Router"]
    Val -->|"異常或低信心"| UI["Angular 21 Review Console<br/>PDF.js 高亮 + Email 檢視 + 欄位修正"]
    UI -->|"人工核准 + Re-Validate"| Outbox
    API --> Metrics["Metrics & Quality Dashboard<br/>Exact Match / Evidence Rate / Wilson CI"]
```

---

## 技術棧

| 層級 | 技術與版本 | 職責 |
|---|---|---|
| **Backend / Orchestrator** | C# / .NET 8.0 LTS (ASP.NET Core + EF Core) | 狀態機、檔案儲存、Prompt 組裝、確定性驗證閘門、覆核稽核 API、Outbox 背景派送、品質指標 |
| **Document Parser** | Python 3.12 + PyMuPDF + PaddleOCR 3.3.2 + Pydantic | 原生 PDF 解析、品質評估與自動 OCR Fallback、表格還原、Email `.eml` 與附件拆解 |
| **Local LLM Inference** | Ollama (`dg-request-phi4-mini:v3-q8`, `dg-request-qwen25-3b:v3`, `llama3.1:latest`) | 本機結構化 JSON 抽取（微調 `Phi-4-mini v3 Q8_0` 達 **91.6% Leaf F1 / 17.2s**，詳見 [Stage 6 加速報告](docs/reports/dg_request_v1/round3/stage_6_phi4_acceleration.md)） |
| **Frontend Console** | Angular 21 + PDF.js | 文件上傳與流程控制、Review Queue、PDF BBox / Email 證據高亮覆核工作台、Metrics Dashboard |
| **Database** | SQLite 3 (WAL mode) | 控制面資料持久化（`documents`, `document_events`, `canonical_samples`, `review_audit`, `outbox_messages`） |

---

## 專案目錄結構

```text
.
├── backend/                     # .NET 8 解決方案 (DocExtraction.sln)
│   ├── src/
│   │   ├── DocExtraction.Api/            # REST API、Outbox BackgroundService、Middleware
│   │   ├── DocExtraction.Application/    # 業務服務、Prompt 組裝、確定性驗證、Metrics
│   │   ├── DocExtraction.Domain/         # 領域實體、狀態機 (DocumentStateMachine)
│   │   └── DocExtraction.Infrastructure/ # SQLite Persistence、Ollama Client、Python Parser Client、Output Adapters
│   └── tests/
│       ├── DocExtraction.Tests.Unit/
│       └── DocExtraction.Tests.Integration/
├── parser/                      # Python 文件解析 CLI 與單元測試
│   ├── document_parser/         # pdf_parser, email_parser, ocr_adapter, table_detector, quality
│   ├── schemas/                 # DocumentRepresentation Pydantic 模型
│   └── tests/                   # 測試與合成檔案生成器 (generate_fixtures.py)
├── frontend/                    # Angular 21 Evidence Review Console
├── config/                      # 版本化 Schema、驗證規則、System Prompt、Canonical Samples、Master Data
├── tests/fixtures/              # 測試用 PDF（原生／掃描）與 Email 樣本
├── docs/                        # V1 & V2 系統規格書、開發計畫、環境與維運手冊
└── .env.example                 # 環境變數設定範本
```

---

## 快速開始（Quick Start）

> 完整環境盤點與維運排錯請參考 [`docs/ops/ENVIRONMENT.md`](docs/ops/ENVIRONMENT.md) 與 [`docs/ops/DEPLOYMENT_AND_OPERATIONS.md`](docs/ops/DEPLOYMENT_AND_OPERATIONS.md)。

### 1. 前置需求
- **.NET 8 SDK**（LTS）
- **Python 3.12**（含 `PyMuPDF`、`PaddlePaddle 3.0`、`PaddleOCR 3.3.2`、`Pydantic 2`）
- **Ollama**（已拉取 `llama3.1:latest` 或 `qwen2.5-coder:7b`，預設監聽 `http://localhost:11434`）
- **Node.js 22+** 與 **npm**（Angular 21）

### 2. 確認本機 Ollama 就緒
```powershell
ollama list
```

### 3. 啟動 C# Backend API（含 SQLite 初始化與 Outbox Dispatcher）
```powershell
cd backend/src/DocExtraction.Api
dotnet run --urls "http://127.0.0.1:5106"
```
- Swagger UI：`http://127.0.0.1:5106/swagger/index.html`
- Health Check：`GET http://127.0.0.1:5106/api/health`

### 4. 啟動 Angular 21 前端覆核介面
```powershell
cd frontend
npm install
npm start
```
- **Extraction Results（依 Table 欄位定義檢視模型擷取結果與即時 Dry-Run）**：`http://localhost:4200/#/results`（GitHub Pages：`https://brucechen14.github.io/Document-Extraction/`）
- **Documents（上傳與單步執行）**：`http://localhost:4200/#/documents`
- **Review Queue（人工覆核佇列）**：`http://localhost:4200/#/reviews`
- **Metrics Dashboard（品質指標與自動放行抽檢）**：`http://localhost:4200/#/metrics`

---

## 執行測試

```powershell
# 1. Python Parser 單元測試（含 PaddleOCR）
$env:PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK="True"
$env:DISABLE_MODEL_SOURCE_CHECK="True"
python -m unittest discover -s "parser/tests" -p "test_*.py" -v

# 2. C# 單元測試
dotnet test backend/tests/DocExtraction.Tests.Unit/DocExtraction.Tests.Unit.csproj -c Release

# 3. C# 整合與端到端測試
dotnet test backend/tests/DocExtraction.Tests.Integration/DocExtraction.Tests.Integration.csproj -c Release

# 4. Angular 建置與測試
cd frontend
npm run build
npm test -- --watch=false
```

---

## V1 → V2 演進與新類型導入流程

### 為什麼從 V1 升級到 V2？

V1 已驗證完整的端到端閉環（Parser → LLM → C# Validator → Review UI → Outbox → Metrics），但僅支援單一 `SI_V1` 且採 Prompt-driven。V2 的定位是**保留 V1 既有成果不推倒重來**，將其升格為 Domain-native AI 平台的第一個落地任務（`shipping.document.extract`），並打通「多文件類型、多格式、寫入既有專屬 DB Table、以及領域模型特化」的完整路徑：

| 面向 | V1（已完成） | V2（演進目標） |
|---|---|---|
| 平台角色 | 單一 `SI_V1` 文件擷取管線 | Domain-native AI Core（`Task Registry` + `Task Runtime` + `Model Registry`） |
| 文件類型與導入 | 寫死 `SI_V1` | 餵入既有業務 Table DDL → 自動產草稿、人工定稿輸出 JSON 格式 → 註冊即用（支援 `SI`、`OOG`、`DG Booking` 等且互不影響） |
| 輸入格式 | `.pdf`、`.eml`、圖片 | 新增 `.docx`、`.msg` 與單案件自動分類（`shipping.document.classify`） |
| 驗證與寫入 DB | 寫死 SI 規則；僅輸出 JSON 檔或單一 HTTP | 共用證據驗證 + 內建規則積木 + 通用 DB Table Writer（支援 `constantColumns`、`HEADER_PK`、`projection_links` 冪等對應）；複雜特例才選配局部 Plugin |
| 覆核介面 | 寫死 SI 表單 | Schema-Driven 動態表單 + `.docx` Structured Block Viewer |
| 模型能力 | 通用 7B/8B + 長 System Prompt + Few-shot | 透過 `Model Registry` 並存 `prompt` 與 `finetuned`（極簡標頭、Zero-shot）模式，搭配版型分組 Locked Benchmark 進行 QLoRA 特化實驗 |

### V2 新文件類型導入流程（以既有 `OOG` + 新增 `DG Booking` 為例）

```mermaid
flowchart LR
    S1["1. 餵入既有 Table DDL<br/>(主表 + 子表 CREATE TABLE)"] --> S2["2. 自動產草稿 + 人工定稿<br/>輸出 JSON 格式與欄位對應 (spec.json)"]
    S2 --> S3["3. 進入標準抽取閉環<br/>Parse → Extract → Validate → Review → DB Write"]
    S3 --> S4["4. 與 OOG / SI 共存<br/>設定、DB、UI、Model Profile 完全隔離互不影響"]
```

### V2 分階段實作計畫（Phase V2-1 ～ V2-6）

> **開發分支策略**：V2 各階段功能開發一律於獨立 Feature / V2 分支執行，經測試與驗收通過後再合併回 `main`。

1. **Domain-native Core & Model Registry（V2-1）**：抽離 `Task Registry`、`ITaskRuntime`（支援 `dryRun` 無狀態評測）與 `Model Registry`（支援 `prompt` ↔ `finetuned` 推論模式切換），補齊 `verified_extraction_json` 與既有 SQLite 安全升級機制。
2. **Spec 驅動引擎與通用 DB Writer（V2-2）**：徹底去 SI 硬編碼；每種文件類型採獨立 `spec.json` 目錄隔離，支援內建規則積木、動態覆核表單與通用 DB Table Writer（含 `constantColumns`、`HEADER_PK` 外鍵傳遞與 `projection_links` 冪等追蹤），複雜情境則選配局部 Plugin。
3. **DDL 導入生成器與多格式支援（V2-3）**：餵入既有 Table `CREATE TABLE` DDL 自動產草稿 `spec.json` 與輸出 JSON 格式；補齊 `.docx` / `.msg` 解析與單案件自動分類（`shipping.document.classify`）。
4. **多類型隔離實戰演練（V2-4）**：驗證 `SI_V1`、`OOG_V1`、`DG_BOOKING_V1` 共存於同一平台、寫入各自專屬 DB Table 且完全互不影響。
5. **Benchmark 考場與資料飛輪（V2-5）**：依客戶／版型分組切分（Grouped Split）建立固定考卷與標準 JSONL 匯出工具。
6. **正式 DDL 接軌與 QLoRA 特化實驗（V2-6）**：匯入公司正式 Table DDL、累積真實標註資料，訓練低 Prompt 依賴的航運領域特化模型並以固定 Benchmark 驗收上線。

---

## 文件索引（`docs/`）

### 系統與研究規格（`docs/specs/`）
- [V1 詳細實作規格](docs/specs/Document_Extraction_V1_Implementation_Spec.md)
- [Domain-native AI Core 規格書](docs/specs/Domain_Native_AI_Core_Spec.md)
- [文件擷取系統 V2 規格書（DDL 導入與隔離架構）](docs/specs/Document_Extraction_V2_Spec.md)
- [領域模型特化研究規格書（Benchmark / QLoRA）](docs/specs/Domain_Model_Research_Spec.md)
- [模型擷取結果檢視介面規格與部署手冊（Table-Driven UI + GitHub Pages）](docs/specs/Model_Extraction_Results_UI_Spec.md)

### 實作與訓練計畫（`docs/plans/`）
- [V1 實作開發計畫](docs/plans/IMPLEMENTATION_PLAN.md)
- [V2 分階段實作開發計畫](docs/plans/V2_IMPLEMENTATION_PLAN.md)
- [V2-6 Round 3 雙模型 QLoRA 訓練計畫](docs/plans/V2_6_ROUND3_TRAINING_PLAN.md)

### 環境、盤點與維運手冊（`docs/ops/`）
- [專案現況盤點報告](docs/ops/PROJECT_DISCOVERY.md)
- [本機開發環境盤點](docs/ops/ENVIRONMENT.md)
- [部署與維運操作手冊](docs/ops/DEPLOYMENT_AND_OPERATIONS.md)
- [待業務與技術確認清單](docs/ops/OPEN_QUESTIONS.md)

### 訓練與測試報告（`docs/reports/`）
- [DG Request V1 — Round 1–2 QLoRA 實驗紀錄](docs/reports/dg_request_v1/round1_2_experiment_log.md)
- `docs/reports/dg_request_v1/round3/`（Round 3 各 Stage 驗證與 PK 報告）
