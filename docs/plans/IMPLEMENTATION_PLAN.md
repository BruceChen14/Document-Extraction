# 異質文件資料擷取系統 V1 — 實作開發計畫 (IMPLEMENTATION_PLAN.md)

> **專案版本：** V1.0  
> **制定日期：** 2026-11-18  
> **依據規格：** `docs/specs/Document_Extraction_V1_Implementation_Spec.md`  
> **環境盤點依據：** `docs/ops/PROJECT_DISCOVERY.md` 及 `docs/ops/ENVIRONMENT.md`  
> **原則提醒：** Antigravity 在每一階段開始前需經審查，一次只執行一個 Phase，禁止跨階段自行撰寫後續程式碼。

---

## 0. 專案整體階段藍圖

```mermaid
flowchart LR
    P0[Phase 0<br/>現況盤點與計畫] --> P1[Phase 1<br/>後端基礎與狀態機]
    P1 --> P2[Phase 2<br/>Python 文件解析器]
    P2 --> P3[Phase 3<br/>LLM 擷取與 Prompt]
    P3 --> P4[Phase 4<br/>確定性驗證閘門]
    P4 --> P5[Phase 5<br/>Angular 人工覆核]
    P5 --> P6[Phase 6<br/>Outbox 與輸出]
    P6 --> P7[Phase 7<br/>指標評估與收尾]
```

---

## Phase 1 — 後端基礎、資料庫與狀態機 (Foundation / Database / State Machine)

### 1.1 目標
建立以 C# (.NET 8.0 LTS) 為核心的 Web API / Orchestrator 基礎架構，包含 SQLite 資料庫存取、Migration、Domain 狀態機模型、檔案儲存及冪等性（Idempotency）管理。

### 1.2 預計新增／修改檔案清單
```text
/backend
  /src
    /DocExtraction.Api
      Program.cs
      appsettings.json
      appsettings.Development.json
      Controllers/DocumentsController.cs
      Controllers/HealthController.cs
      DocExtraction.Api.csproj
    /DocExtraction.Domain
      Entities/Document.cs
      Entities/DocumentEvent.cs
      Entities/CanonicalSample.cs
      Entities/ReviewAudit.cs
      Entities/OutboxMessage.cs
      Enums/DocumentStatus.cs
      Enums/SourceType.cs
      Enums/ExtractionFieldStatus.cs
      Events/IDomainEvent.cs
      Exceptions/InvalidStateTransitionException.cs
      DocExtraction.Domain.csproj
    /DocExtraction.Application
      Interfaces/IDocumentRepository.cs
      Interfaces/IFileStorageService.cs
      Interfaces/IStateTransitionService.cs
      DTOs/UploadDocumentRequest.cs
      DTOs/DocumentSummaryDto.cs
      Services/DocumentOrchestrationService.cs
      Services/StateTransitionService.cs
      DocExtraction.Application.csproj
    /DocExtraction.Infrastructure
      Persistence/DocEngineDbContext.cs
      Persistence/Migrations/...
      Persistence/Repositories/DocumentRepository.cs
      Storage/LocalFileStorageService.cs
      DocExtraction.Infrastructure.csproj
  /tests
    /DocExtraction.Tests.Unit
      Domain/StateTransitionTests.cs
      Storage/FileStorageTests.cs
      DocExtraction.Tests.Unit.csproj
    /DocExtraction.Tests.Integration
      Persistence/DatabaseMigrationTests.cs
      Api/DocumentsApiTests.cs
      DocExtraction.Tests.Integration.csproj
  DocExtraction.sln
```

### 1.3 具體工作項目
1. **建立 .NET 8 Solution 與分層專案**：
   - 建立 `DocExtraction.sln`，加入 Api、Application、Domain、Infrastructure 及測試專案，統一設定 `<TargetFramework>net8.0</TargetFramework>`。
2. **實作 Domain 實體與合法狀態機**：
   - 定義 12 個狀態轉換規則（`RECEIVED` → `PARSING` → `PARSED` → `EXTRACTING` → `EXTRACTED` → `AUTO_APPROVED` / `PENDING_REVIEW` 等）。
   - 禁止非法狀態躍遷，每次轉換自動拋出或記錄 `DocumentEvent`。
3. **建立 SQLite EF Core DbContext 與 Migration**：
   - 建立 5 張資料表：`documents`、`canonical_samples`、`document_events`、`review_audit`、`outbox_messages`。
   - 建立必要之 Index（`status`、`parent_doc_id`、`schema`、`sha256` 等）。
   - 啟用 SQLite WAL 模式與 Foreign Keys 支援。
4. **本機檔案儲存與 SHA-256 運算服務**：
   - 實作安全路徑產生機制（避免 Path Traversal），以 Content-Addressed Path 或安全 GUID 命名儲存原始文件。
5. **文件接入 API 與 Idempotency 檢查**：
   - `POST /api/documents/upload` 支援上傳 PDF、EML。
   - 實作 `idempotency_key` 檢查，重複上傳回傳既有 `docId` 與 `isDuplicate = true`。
6. **健康檢查 API 與全域錯誤處理**：
   - 提供 `GET /api/health` 檢測 SQLite 資料庫連線及磁碟狀態。

### 1.4 驗收條件與測試方式
- **驗收條件：**
  - C# Web API 可透過 `dotnet run` 成功啟動。
  - SQLite Migration 可在空白環境中全自動完成建表，外鍵與索引齊備。
  - 呼叫上傳 API 能成功儲存檔案並在 `documents` 表建立 `RECEIVED` 狀態紀錄。
  - 傳送相同 `Idempotency-Key` 時，系統回傳原有紀錄且不重複產生事件。
  - 嘗試進行未定義之狀態跳躍（如直接從 `RECEIVED` 變更為 `AUTO_APPROVED`）會拋出自定義例外並被拒絕。
- **測試方式：**
  - 單元測試：`StateTransitionTests` 覆蓋所有狀態轉換之正反案例。
  - 整合測試：使用記憶體或本機臨時 SQLite 檔案執行 `DatabaseMigrationTests` 與 `DocumentsApiTests`。

### 1.5 需要使用者決定的事項
1. **原始上傳檔案保留目錄：** 預設建議為專案根目錄 `./data/raw`，請確認是否符合本機磁碟配置。

---

## Phase 2 — Python 文件解析器 (Python Document Parser)

### 2.1 目標
建立獨立 Python CLI 解析工具，透過本機已驗證的 Conda 環境（`ocr_312`，含 PyMuPDF 1.26 與 PaddleOCR 3.3.2），完成原生 PDF 文字提取、掃描 PDF OCR Fallback、表格結構識別、正規化 bbox 座標轉換及 EML 郵件拆解，輸出結構化 `DocumentRepresentation.json`。

### 2.2 預計新增／修改檔案清單
```text
/parser
  parse_document.py
  requirements.txt
  /document_parser
    __init__.py
    cli.py
    config.py
    pdf_parser.py
    ocr_adapter.py
    email_parser.py
    table_parser.py
    geometry.py
  /schemas
    document_representation.py (Pydantic models)
  /tests
    conftest.py
    test_pdf_parser.py
    test_ocr_adapter.py
    test_email_parser.py
    test_geometry.py
/tests/fixtures
  /pdf_native/sample_native.pdf
  /pdf_scanned/sample_scanned.pdf
  /email/sample_with_attachment.eml
```

### 2.3 具體工作項目
1. **定義 `DocumentRepresentation` JSON 契約（Pydantic）**：
   - 包含 `page_num`、`blocks`（含 `block_id`、`type`、`text`、`reading_order`、`bbox` `[x0, y0, x1, y1]`、`source_method`、`table_id`、`row`、`col` 等）。
2. **實作 PDF Native 文字抽取與品質評估**：
   - 使用 PyMuPDF 提取字元、文字行與座標。
   - 計算可列印字元比例、Replacement Character 比例與文字密度，低於閾值自動觸發 OCR Fallback。
3. **整合本機 PaddleOCR 3.3.2 辨識器**：
   - 建立 `PaddleOCRAdapter`，直接調用本機 `C:\Users\chen0205\.paddlex\official_models` 權重。
   - 設定 `DISABLE_MODEL_SOURCE_CHECK=True`。
   - 使用 3.3.2 `.predict()` 介面，解析 `rec_texts`、`rec_scores`、`rec_boxes`，轉換為相對頁面正規化座標（`NORMALIZED_TOP_LEFT`）。
4. **實作 Email EML MIME 與附件拆解**：
   - 解析 Subject、From、To、Date、Message-ID。
   - 區隔 `latest_body` 與 `quoted_history`。
   - 拆解 PDF 附件並輸出至指定目錄，標記附件來源關聯。
5. **產生唯一且穩定的 Block ID**：
   - PDF 文字：`P{page}_B{seq}`。
   - PDF 表格儲存格：`P{page}_T{table}_R{row}_C{col}`。
   - Email 內文與表格：`E_BODY_B{seq}`、`E_BODY_T{t}_R{r}_C{c}`。
6. **建立 CLI 介面**：
   - 接受參數：`--input <path> --output <json_path> --source-type <type> [--dpi 300]`。
   - 執行結果以 Exit Code 與 JSON 檔案回應，Python 程式碼絕不直連 SQLite。

### 2.4 驗收條件與測試方式
- **驗收條件：**
  - Native PDF 可產出保留座標之完整 Representation JSON。
  - 掃描件 PDF 可在完全離線情況下載入本機已安裝 PaddleOCR 辨識，不觸發網路下載。
  - 所有 bbox 均正確落在 `[0.0, 1.0]` 區間內。
  - EML 檔案能正確拆解出標頭、最新內文與附件。
  - 遇到損毀檔案能回傳非 0 Exit Code 及清楚的 JSON 錯誤訊息，不異常崩潰。
- **測試方式：**
  - 使用 pytest 針對 `/tests/fixtures` 執行自動化測試。

### 2.5 需要使用者決定的事項
1. **是否提供實際脫敏 (Sanitized) 之 SI/BL 測試 PDF 與 EML 檔案？** 若無，初期將使用以 ReportLab / Synthetic 產生之標準模擬測試檔。

---

## Phase 3 — DerivedText、典範樣本與 LLM 擷取 (DerivedText / Canonical Samples / LLM Extraction)

### 3.1 目標
在 C# Application 端建立 `DerivedText` 組裝器（含 Block ID 標註與 Namespace 隔離）、建構 `SI_V1` Schema 與版本化 System Prompt，整合 Ollama 本機推論 API（以 `llama3.1:latest` 為主、`qwen2.5-coder:7b` 為對照），產生符合契約之 Draft Extraction JSON。

### 3.2 預計新增／修改檔案清單
```text
/config
  /schemas
    si_v1.schema.json
  /prompts
    si_v1.system.md
  /canonical_samples
    si_v1.samples.json
/backend
  /src
    /DocExtraction.Application
      Interfaces/IExtractionProvider.cs
      Interfaces/IDerivedTextBuilder.cs
      Services/DerivedTextBuilder.cs
      Services/PromptAssemblyService.cs
      DTOs/DraftExtractionResult.cs
    /DocExtraction.Infrastructure
      Llm/OllamaExtractionProvider.cs
      Llm/OllamaChatRequestDto.cs
      Llm/OllamaChatResponseDto.cs
  /tests
    /DocExtraction.Tests.Unit
      Services/DerivedTextBuilderTests.cs
      Services/PromptAssemblyServiceTests.cs
      Llm/OllamaProviderParsingTests.cs
```

### 3.3 具體工作項目
1. **實作 DerivedTextBuilder**：
   - 依照 DocumentRepresentation 中的 `reading_order` 排序。
   - 產出 `[TARGET:P1_B01] ...` 標記格式，保留表格列（Row 1: `[TARGET:...] | [TARGET:...]`）。
   - 預設排除 Email `quoted_history`。
2. **實作 Example 與 Target Namespace 隔離**：
   - 典範樣本使用 `[EXAMPLE_01:P1_B01]`，與目標文件之 `[TARGET:P1_B01]` 嚴格隔離。
3. **建立 SI_V1 Schema、Canonical Samples 與 System Prompt**：
   - 建立 `si_v1.schema.json` 與 `si_v1.system.md`。
   - 建立 2~3 筆經人工確認之 Canonical Few-shot 樣本。
   - 要求模型僅輸出 `rawValue`、`status` (`PRESENT | NOT_FOUND | UNREADABLE | AMBIGUOUS`) 及 `evidence: [{blockId, quote}]`，絕不讓模型輸出 bbox 或自評信心度。
4. **實作 OllamaExtractionProvider**：
   - 呼叫本機 `http://localhost:11434/api/chat`。
   - 支援傳入 `format: "json"`、`stream: false`、`temperature: 0`。
   - 具備逾時控制（Timeout）、連線重試機制與安全長度檢查（超出長度標記 `DOCUMENT_TOO_LONG`）。
5. **串接 C# 背景推論排程**：
   - 將推論結果寫入 `documents.draft_json`，更新狀態至 `EXTRACTED`，並記錄 `model_name`、`prompt_version` 與推論耗時。

### 3.4 驗收條件與測試方式
- **驗收條件：**
  - 能對測試 Representation 產出合法的 Draft JSON。
  - 模型輸出的 Evidence Block ID 均為 `TARGET:` 開頭，絕無引述 `EXAMPLE:` 的 Block ID。
  - 非空欄位（`PRESENT`）皆附帶原始 `rawValue` 與至少一筆 Evidence。
  - 不存在之欄位回傳 `NOT_FOUND`，且 `rawValue` 為 null。
- **測試方式：**
  - 單元測試：DerivedTextBuilder 格式驗證、Namespace 隔離測試、Ollama DTO 序列化/反序列化測試。
  - 整合測試：呼叫本機真實運行的 Ollama API 執行真實檔案擷取測試。

### 3.5 需要使用者決定的事項
1. **初期預設推論模型：** 依 Phase 0 盤點確認，預設採用 `llama3.1:latest`，並保留切換至 `qwen2.5-coder:7b` 之選項。

---

## Phase 4 — C# 確定性驗證閘門 (Deterministic Validation Gate)

### 4.1 目標
在 C# 後端實作嚴格、確定性的分層驗證器，作為資料放行的唯一裁決者。檢查 JSON 結構、狀態一致性、Evidence 有效性（存在性、引用吻合度、支持度）、必填欄位、格式與代碼映射，決定文件自動放行（`AUTO_APPROVED`）或轉入人工覆核（`PENDING_REVIEW`）。

### 4.2 預計新增／修改檔案清單
```text
/config
  /master_data
    ports.json
    container_types.json
/backend
  /src
    /DocExtraction.Domain
      Validation/ValidationError.cs
      Validation/ValidationSeverity.cs (BLOCKING_ERROR, WARNING, INFO)
      Validation/ValidationResult.cs
    /DocExtraction.Application
      Interfaces/IDeterministicValidator.cs
      Interfaces/IMasterDataService.cs
      Services/DeterministicValidator.cs
      Services/NormalizerService.cs
      Validation/Rules/JsonSchemaRule.cs
      Validation/Rules/StatusConsistencyRule.cs
      Validation/Rules/EvidenceIntegrityRule.cs
      Validation/Rules/RequiredFieldsRule.cs
      Validation/Rules/ContainerChecksumRule.cs
      Validation/Rules/WeightParsingRule.cs
      Validation/Rules/MasterDataLookupRule.cs
  /tests
    /DocExtraction.Tests.Unit
      Validation/EvidenceValidationTests.cs
      Validation/ContainerChecksumTests.cs
      Validation/WeightNormalizerTests.cs
      Validation/DeterministicValidatorTests.cs
```

### 4.3 具體工作項目
1. **第一層：JSON / Schema 驗證**：
   - 驗證結構可完整解析、必要的欄位物件與合法 status 齊備。
2. **第二層：Status 一致性檢核**：
   - `PRESENT` 時 `rawValue` 必須非空且有 Evidence。
   - `NOT_FOUND` / `UNREADABLE` / `AMBIGUOUS` 時 `rawValue` 必須為 null。
3. **第三層：Evidence 深度檢核（核心功能）**：
   - 檢查 `blockId` 確實存在於當前文件的 DocumentRepresentation。
   - 檢查 `quote` 逐字包含於該 Block 文字中。
   - 檢查 `rawValue` 確實受該 Quote 支持。
   - 表格資料同一 Container 之 ContainerNo、IsoType、GrossWeight 需核對是否來自同一 Row。
4. **第四層：必填欄位與格式標準化**：
   - 檢查 BookingNo、Shipper、Containers 等必填項。
   - 實作 ISO 6346 貨櫃號碼檢查碼（Check Digit）演算法。
   - 解析毛重數值與單位（轉為標準 KG）。
   - 本地 Master Data 映射港口 UN/LOCODE 與櫃型代碼。
5. **放行決策分流與正規化 Final JSON 產生**：
   - 零 Blocking Error 標記 `AUTO_APPROVED`，產生 `final_json`。
   - 有任何 Blocking Error、模糊性或證據不合，標記 `PENDING_REVIEW`，將完整錯誤清單寫入 `validation_errors`。

### 4.4 驗收條件與測試方式
- **驗收條件：**
  - Evidence 引用不存在的 Block ID 一律被攔截（`INVALID_EVIDENCE_ID`）。
  - Quote 篡改或不存在於原文一律被攔截（`EVIDENCE_QUOTE_MISMATCH`）。
  - rawValue 與 Quote 不符一律被攔截（`EVIDENCE_VALUE_MISMATCH`）。
  - 貨櫃檢驗碼錯誤能正確產生 Blocking Error。
  - 驗證通過之案件能產出包含原始值、正規化值及來源 Provenance 之標準 `final_json`。
- **測試方式：**
  - 大量單元測試（xUnit）針對上述各種異常狀況建立邊界測試，覆蓋率 100%。

### 4.5 需要使用者決定的事項
1. **`SI_V1` 初始 Blocking 規則清單**：請確認 POL / POD 是否允許相同？`notifyParty` 是否可選？（預設依規格書設定為可選）。

---

## Phase 5 — Angular 人工覆核介面 (Review UI)

### 5.1 目標
建構 Angular 21 人工覆核前端系統，提供待審佇列（Review Queue）、PDF.js 文件雙欄預覽、normalized bbox 高亮疊加、表單修改、手動補入 Evidence、草稿暫存與重新驗證核准功能。

### 5.2 預計新增／修改檔案清單
```text
/frontend
  package.json
  angular.json
  tsconfig.json
  /src
    /app
      /core
        /services/document-api.service.ts
        /services/review-api.service.ts
        /models/document.model.ts
        /models/representation.model.ts
      /features
        /document-list
          document-list.component.ts
          document-list.component.html
        /review
          review-container.component.ts
          review-container.component.html
          /components
            pdf-viewer/pdf-viewer.component.ts
            email-viewer/email-viewer.component.ts
            evidence-overlay/evidence-overlay.component.ts
            extraction-form/extraction-form.component.ts
            error-panel/error-panel.component.ts
/backend
  /src
    /DocExtraction.Api
      Controllers/ReviewsController.cs
```

### 5.3 具體工作項目
1. **初始化 Angular 21 專案**：
   - 整合 `pdfjs-dist`，配置 Worker 路徑與樣式。
2. **實作文件佇列清單**：
   - 瀏覽 `PENDING_REVIEW` 文件，顯示來源、時間、錯誤摘要。
3. **實作雙欄 PDF 預覽與 Evidence 高亮疊加**：
   - 左側渲染 PDF 頁面。
   - 依 normalized bbox `[x0, y0, x1, y1]` 動態繪製半透明色彩標記。
   - 點擊右側欄位，左側自動捲動定位至該區塊並加強高亮；錯誤區塊紅色標記。
4. **實作右側結構化表單**：
   - 顯示欄位原始擷取值、正規化值、狀態與驗證錯誤。
   - 支援直接修改欄位值、新增/刪除 Container 列。
   - 支援在 PDF 上手動框選新增 Manual Evidence。
5. **後端覆核 API 與重新驗證**：
   - `PUT /api/reviews/{docId}/draft` 保存工作副本。
   - `POST /api/reviews/{docId}/approve` 提交覆核。後端重新執行完整 C# Validator，有 Blocking Error 拒絕核准，無錯誤更新為 `HUMAN_APPROVED` 並記錄 `review_audit`。

### 5.4 驗收條件與測試方式
- **驗收條件：**
  - 操作人員可從清單點開待覆核案件。
  - 點擊欄位左側 PDF 準確跳轉並框出對應 Evidence。
  - 存在 Blocking Error 時前端明確顯示錯誤，後端核准端點會拒絕核准。
  - 修正所有錯誤後提交核准，文件狀態成功更新為 `HUMAN_APPROVED`，原始 Draft 不受破壞，修改軌跡寫入 `review_audit`。
- **測試方式：**
  - 前端單元測試（Jasmine / Karma）與端到端瀏覽器手動點擊驗收。

### 5.5 需要使用者決定的事項
1. **覆核者帳號身分**：V1 初始是否使用固定系統身分或匿名 Reviewer 標記？（規格建議初期若無登入系統先採預設值）。

---

## Phase 6 — 最簡化 Outbox 與輸出適配器 (Minimal Output / Outbox)

### 6.1 目標
完成資料定稿後的自動導出閉環。使用 SQLite 本地事務保證 `final_json` 寫入與 `outbox_messages` 建立之原子性；由單一序列化 BackgroundService 負責處理投遞，實作 `FileOutputAdapter` 將標準 JSON 寫入匯出目錄。

### 6.2 預計新增／修改檔案清單
```text
/backend
  /src
    /DocExtraction.Application
      Interfaces/IDocumentOutputAdapter.cs
      Services/OutboxDispatcherService.cs
    /DocExtraction.Infrastructure
      Output/FileOutputAdapter.cs
      Output/HttpOutputAdapter.cs (保留介面擴充)
      BackgroundServices/OutboxDispatcherBackgroundService.cs
  /tests
    /DocExtraction.Tests.Integration
      Output/OutboxDispatcherTests.cs
```

### 6.3 具體工作項目
1. **同交易寫入 Outbox**：
   - 當文件狀態變更為 `AUTO_APPROVED` 或 `HUMAN_APPROVED` 時，在同一 SQLite Transaction 中寫入 `outbox_messages`（狀態為 `PENDING`）。
2. **實作單一序列化 Dispatcher BackgroundService**：
   - 定期輪詢到期之 `PENDING` 與 `RETRY_WAIT` 訊息。
   - 逐筆處理，呼叫設定的 Output Adapter。
3. **實作 FileOutputAdapter**：
   - 將標準 JSON 輸出至 `./data/exports/{target_schema}/{doc_id}.json`。
4. **重試與 Dead Letter 機制**：
   - 指數退避重試（10s, 30s, 2m, 10m），超過 5 次進入 `DEAD_LETTER`。
   - 投遞成功更新為 `SENT`，並將文件狀態標記為 `DISPATCHED`。

### 6.4 驗收條件與測試方式
- **驗收條件：**
  - 無論自動放行或人工核准，均能在同一交易內產生 Outbox 訊息。
  - BackgroundService 能在數秒內將定稿 JSON 成功匯出至 `./data/exports/`。
  - 匯出成功後文件狀態變更為 `DISPATCHED`，且標記 `dispatched_at`。
- **測試方式：**
  - 整合測試模擬輸出失敗情境，確認退避重試與最終寫檔之正確性。

### 6.5 需要使用者決定的事項
1. **匯出檔案格式與命名慣例**：預設為 `{docId}_{schema}.json`，請確認是否有特定命名格式需求。

---

## Phase 7 — 監控、統計與端到端驗收 (Metrics / E2E / Hardening)

### 7.1 目標
建立指標 API 與統計查詢，跑通端到端自動放行與人工覆核兩條完整流程，加入全流程異常注入測試（逾時、檔案損毀、重複上傳），產出系統部署手冊與操作說明。

### 7.2 預計新增／修改檔案清單
```text
/backend
  /src
    /DocExtraction.Api
      Controllers/MetricsController.cs
    /DocExtraction.Application
      Services/MetricsService.cs
      DTOs/MetricsOverviewDto.cs
  /tests
    /DocExtraction.Tests.E2E
      EndToEndFlowTests.cs
/docs
  DEPLOYMENT.md
  OPERATION_MANUAL.md
  OPEN_QUESTIONS.md
```

### 7.3 具體工作項目
1. **實作品質與營運指標 API**：
   - `GET /api/metrics/overview`：總接入數、解析成功率、自動放行率、人工覆核率。
   - 統計依據 `auto_approved_at` 歷史事件，避免狀態變為 `DISPATCHED` 後統計失真。
2. **端到端流程 A 驗收（自動放行閉環）**：
   - 上傳清晰 PDF → 解析 → LLM 擷取 → 驗證通過 → `AUTO_APPROVED` → Outbox 導出 → `DISPATCHED`。
3. **端到端流程 B 驗收（人工覆核閉環）**：
   - 上傳含錯誤之掃描件 → 驗證攔截 → `PENDING_REVIEW` → UI 修正 → 重新驗證核准 → `HUMAN_APPROVED` → Outbox 導出 → `DISPATCHED`。
4. **異常防禦與硬化測試 (Hardening)**：
   - 測試重複檔案上傳（Idempotency）。
   - 測試超過長度文件（標記 `DOCUMENT_TOO_LONG`）。
   - 測試 Prompt Injection 攻擊文字（確認不被當成指令執行）。
5. **產出交付文檔**：
   - 撰寫 `docs/DEPLOYMENT.md`（啟動與部署步驟）與 `docs/OPERATION_MANUAL.md`。

### 7.4 驗收條件與測試方式
- **驗收條件：**
  - 流程 A 與流程 B 端到端驗收測試 100% 通過。
  - 任何無法驗證或有疑慮之文件均安全停留在人工覆核佇列，絕不靜默遺失。
  - 各項指標計算準確，且無資料競爭問題。
- **測試方式：**
  - 執行自動化 E2E 測試套件，並產出驗收報告。

---

## 8. 開發時程與執行審查原則

```text
[審查點 1] Phase 0 盤點與計畫審查 (目前位置) ─── 需使用者核准後進入 Phase 1
   ↓
[審查點 2] Phase 1 後端基礎與狀態機完成 ─────── 驗收 Unit Tests 與 Migration
   ↓
[審查點 3] Phase 2 Python 解析器完成 ──────── 驗收 Representation JSON 與 OCR
   ↓
[審查點 4] Phase 3 LLM 擷取完成 ───────────── 驗收 Draft JSON 與 Evidence
   ↓
[審查點 5] Phase 4 確定性驗證完成 ──────────── 驗收攔截率與放行邏輯
   ↓
[審查點 6] Phase 5 Angular UI 完成 ────────── 雙欄預覽與覆核核准體驗
   ↓
[審查點 7] Phase 6 Outbox 輸出完成 ────────── 檔案閉環輸出確認
   ↓
[審查點 8] Phase 7 E2E 驗收與上線準備 ──────── 系統正式交付
```
