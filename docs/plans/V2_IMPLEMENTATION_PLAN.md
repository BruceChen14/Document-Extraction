# Domain-native 文件擷取平台 V2 — 分階段實作開發計畫（V2_IMPLEMENTATION_PLAN.md）

> **專案版本：** V2.6（Phase V2-1 ～ V2-6 / Round 6 `v6` 已全數完成並合併回 `main`）  
> **更新日期：** 2027-01-02  
> **依據規格：**
> - `docs/specs/Domain_Native_AI_Core_Spec.md`
> - `docs/specs/Document_Extraction_V2_Spec.md`（V2.1：Table DDL 導入＋分級擴充＋多類型隔離）
> - `docs/specs/Domain_Model_Research_Spec.md`
> - 既有基礎：`docs/specs/Document_Extraction_V1_Implementation_Spec.md`（V1 Phase 1～7 已完成）
>
> **終極目標流程驗證基準：**
> 假設 `OOG` 已套用本平台，新增 `DG Booking` 時僅需：
> 1. 餵入目標 Table DDL → 2. 系統自動產草稿、人工定稿輸出 JSON 格式與欄位對應 → 3. 直接進入標準抽取閉環（Parse → Extract → Validate → Review UI → Outbox DB Write）→ 4. 與既有類型並存且**完全互不影響**。
>
> **執行紀律：**
> 1. 一次只執行一個 Phase，每階段完成並通過測試審查後，再進入下一階段。
> 2. **零破壞性原則**：每個 Phase 結束時，既有 V1 單元與整合測試（`dotnet test`、`pytest`、`ng test`）必須維持全綠。
> 3. **無阻斷開發原則**：因正式 SI / OOG / DG Booking 的公司真實 Table DDL 與測試文件尚未到位，**V2-1 ～ V2-5 全部以假設 DDL 與合成測試檔完成引擎與導入工具驗證**，待正式 DDL 與真實檔案到位後於 **V2-6** 直接匯入替換。

---

## 0. V2 階段總覽

```mermaid
flowchart LR
    V21["Phase V2-1<br/>Domain Core &<br/>Model Registry"] --> V22["Phase V2-2<br/>Spec 驅動引擎 &<br/>通用 DB Writer & 動態 UI"]
    V22 --> V23["Phase V2-3<br/>DDL 導入生成器 &<br/>Word/.msg 解析 & 分類"]
    V23 --> V24["Phase V2-4<br/>OOG → 新增 DG Booking<br/>隔離導入實戰演練"]
    V24 --> V25["Phase V2-5<br/>Benchmark 考場 &<br/>資料飛輪匯出"]
    V25 -.->|"取得公司真實 Table DDL 與歷史文件後"| V26["Phase V2-6<br/>匯入正式 DDL 替換<br/>→ 收資料 → QLoRA 特化"]
```

| Phase | 主題 | 優先級 | 完成狀態 | 關鍵交付與紀錄 |
|---|---|---|---|---|
| **V2-1** | Domain-native Core（Task Registry / Runtime）與 Model Registry | P0 | ✅ 已完成 (`b06f898`) | `ITaskRuntime` (`dryRun`)、`Model Registry`、SQLite 冪等升級 |
| **V2-2** | 單一 `spec.json` 驅動核心（共用證據驗證 + 內建規則積木 + 通用 DB Writer + 動態 Review UI） | P0 | ✅ 已完成 (`d4ad2dc`) | `SchemaRegistry`、`GenericTableProjectionHandler`、動態 Review UI |
| **V2-3** | **DDL Onboarding Generator**（餵 DDL 產草稿）+ Word/Msg 解析 + 單案件自動分類 | P0/P1 | ✅ 已完成 (`c3178cc`) | `draft-from-ddl`、`.docx`/`.msg` 解析、`SKIPPED`/Reclassify |
| **V2-4** | 多類型隔離演練：先跑 `SI` + `OOG (Draft)`，再透過 DDL 流程導入 `DG Booking (Draft)` 驗證互不影響 | P1 | ✅ 已完成 (`f3ede81`) | 3 類型隔離 Schema Pack 與端到端隔離回歸測試 |
| **V2-5** | 資料飛輪匯出器、Grouped Split 與 Benchmark 模型評測工具 | P0/P1 | ✅ 已完成 (`0af32f8`) | ChatML Exporter、Grouped Split、Benchmark Harness |
| **V2-6** | 匯入公司正式 `DG_REQUEST_V1` 5 表 DDL → 冷啟動收資料 → Round 1～6 QLoRA 特化與 UI 升級 | P1/P2 | ✅ 已完成 (`6e8a4fe`) | `Phi-4-mini v6 (Q8_0)` **96.7% val10 / 96.6% 新版型 / +12.6pp unseen ZIM**、Compact `sparse_ref`、`DgRequestV1Validator`、Model Compare UI（詳見 [Round 4–6 里程碑報告](../reports/dg_request_v1/round4_6_milestone_log.md)） |

---

## Phase V2-1 — Domain-native Core 骨架與 Model Registry

### 1.1 目標
建立通用 Task Runtime 與 Model Registry，將既有 V1 抽取流程包裝為第一個標準 Domain Task（`shipping.document.extract`），並補齊資料飛輪欄位。

### 1.2 預計新增／修改範圍
- **設定檔 (`config/`)**：
  - 新增 `config/tasks/shipping.document.extract.task.json`
  - 新增 `config/models/model_registry.json`（先註冊既有 Ollama 通用模型 Profile，並預留 `finetuned` Profile 範本）
- **Domain / Infrastructure（DB 擴充與舊庫安全升級）**：
  - `Document` 新增 `ModelProfileId`、`InferenceMode`、`VerifiedExtractionJson`、`TemplateGroup`、`ClassificationJson`
  - 新增 `TaskExecution` Entity（含 `IsDryRun`）與 `task_executions` 表，以及 `ProjectionLink` Entity 與 `projection_links` 表
  - **升級 `DbInitializer`**：由於既有 `EnsureCreatedAsync()` 不會對已存在的 `doc_engine.db` 補新欄位／新表，改實作啟動時冪等 Schema Upgrade（檢查 `PRAGMA table_info` 執行安全 `ALTER TABLE ADD COLUMN` 與 `CREATE TABLE IF NOT EXISTS`，確保 V1 資料零遺失升級）
  - `DocumentValidationService` 與 `DocumentReviewService` 在核准時同步寫入 `VerifiedExtractionJson`
- **Application（Core 契約）**：
  - 新增 `ITaskRegistry`、`ITaskRuntime`（支援 `DryRun = true` 無狀態推論與驗證，不改文件狀態、不建 Outbox）、`IDomainTaskHandler`、`IModelRegistry`
  - 新增 `ShippingDocumentExtractTaskHandler`
  - 升級 `PromptAssemblyService` 支援 `promptMode: "full" | "zero_shot" | "minimal"`，抽出單一標準函式 `BuildMinimalSystemHeader(...)`（供未來微調訓練集與推論共用以防 Train-Serve Skew），並移除第 87 行寫死 SI 字眼（`booking number, port, container number`）的提示詞
- **API**：
  - 新增 `TasksController`（`GET /api/tasks`、`POST /api/tasks/{taskId}/execute`，支援 `dryRun` 旗標）與 `ModelsController`（`GET /api/models`）
  - 既有 `DocumentsController` 維持向下相容

### 1.3 驗收標準
- 既有 V1 所有單元與整合測試全綠，且既有含資料之 V1 SQLite DB 可無痛啟動升級。
- 單元測試驗證 `inferenceMode = finetuned`（`promptMode = minimal`, `useFewShot = false`）能正確略過長 System Prompt 與 Few-shot，且 `dryRun = true` 不改動 `documents` 狀態或建立 Outbox。
- 核准文件後，`documents.verified_extraction_json` 與 `task_executions` 正確落庫。

---

## Phase V2-2 — 單一 `spec.json` 驅動核心、通用 DB Writer 與動態 Review UI

### 2.1 目標
徹底拔除 SI 硬編碼，建立「獨立目錄 Schema Pack（`spec.json`）→ 自動衍生 LLM JSON Schema → 共用證據驗證 + 內建規則積木（可選外掛）→ 動態 Review UI → 通用參數化 DB Writer（可選外掛）」的平台引擎。

### 2.2 預計新增／修改範圍
- **隔離式 Schema Registry**：
  - 建立 `config/schemas/schema_registry.json` 與 `config/schemas/si_v1/spec.json`
  - 新增 `ISchemaRegistry` 與 `ExtractionJsonSchemaGenerator`（從 `spec.json` 自動生成嚴格 JSON Schema 供 Ollama 與 Validator 使用）
  - 取代 `DocumentIngestionService` 的 `SI_V1` 硬編碼檢查；`CanonicalSampleSeeder` 改依 Registry 逐類型匯入
  - 新增 `SchemasController`（`GET /api/schemas`、`GET /api/schemas/{schema}`）
- **驗證引擎拆層 + 內建宣告式規則積木**：
  - 拆分 `DeterministicValidator` 為：
    1. 共用核心（Layer 1～4：依 `spec.json` 驗結構、四態 Status、Evidence 完整性、必填）
    2. 內建宣告式規則與型別解析器（`regex`、`enum`、`weight_kg`、`dimension_cm`、`temperature_c`、`date`、`master_data:*`、`LTE`/`requiredWhen`）
    3. 可選專屬外掛介面 `IDocumentTypeValidator`（將 SI 特有的 ISO 6346 與總重加總抽為 `SiV1Validator`）
- **泛用 Diff 與 Metrics（完整去 SI 硬編碼）**：
  - 重構 `DocumentReviewService.BuildFieldDiffAudits` 與 `MetricsComparisonHelper` 依 `spec.json` 動態比對
  - 同步清除 `MetricsService.cs` 內部 3 處 SI 硬編碼（`GetFieldAccuracyAsync`、`ExtractPresentFieldPathsFromDraft`、`MapFieldPathToRootField`），讓各類型都能獨立統計欄位準確率與 Evidence 合法率
- **Outbox Router + 通用 DB Table Writer**：
  - 新增 `IOutputRouter`、`DatabaseTableOutputAdapter`、`ITableProjectionHandler`
  - 實作 `GenericTableProjectionHandler`（讀取 `spec.json` 主表、`constantColumns` 系統預設值、子表 `parentKeySource: "HEADER_PK"` / `"DOC_ID"` 外鍵傳遞；無 `doc_id` 之既有表透過控制面 `projection_links` 表達成冪等 `UPDATE`/`INSERT`，含嚴格白名單識別字驗證並支援獨立 `BusinessDbConnection`）
  - 建立 `si_headers` + `si_containers` 驗證端到端寫表（保留 `FILE` / `HTTP` 可選並存）
- **前端 Angular 動態化**：
  - `ReviewWorkspaceComponent` 改由 `GET /api/schemas/{schema}` 動態渲染主欄位群組與任意多組子表格
  - `DocumentListComponent` Schema 選單與篩選改為動態載入

### 2.3 驗收標準
- 既有 V1 全部測試全綠。
- 核准 `SI_V1` 後，Outbox 自動透過 `GenericTableProjectionHandler` 冪等寫入 `si_headers` + `si_containers`。
- 新增隔離測試：註冊一個純設定檔（無任何 C# 外掛）的新類型，可完整走完抽取 → 驗證 → 動態 UI → 寫入對應新表，且不影響 `SI_V1`。

---

## Phase V2-3 — DDL Onboarding Generator、多格式解析與單案件分類

### 3.1 目標
打通終極目標的 Step 1 & Step 2（餵入 `CREATE TABLE` DDL 自動長出草稿 `spec.json` 與輸出 JSON 格式預覽），同時補齊 `.docx` / `.msg` 解析與單案件自動分類。

### 3.2 預計新增／修改範圍
- **DDL Onboarding Generator（Step 1 → Step 2 核心工具）**：
  - 實作 `DdlSchemaParser` 與 `SchemaDraftGenerator`（支援解析單表或多張主從表 `CREATE TABLE` DDL，辨識欄位型別、`NOT NULL`、主外鍵，自動過濾系統欄位，產出草稿 `spec.json` 與預覽用的 LLM 輸出 JSON 格式範例）
  - 開放 API：`POST /api/schemas/draft-from-ddl`（及選配 `POST /api/schemas/validate-spec` 驗證人工定稿後的 `spec.json` 與 DB 欄位對應是否合法）
- **Python Parser 擴充 (`parser/`)**：
  - 新增 `document_parser/docx_parser.py`（`python-docx`，輸出統一段落與表格 blocks）
  - 新增 `document_parser/msg_parser.py`（`extract-msg`，輸出與 `.eml` 一致結構）
  - 更新 `cli.py`、`schemas/document_representation.py` 與 `SourceType`（新增 `DOCX`）
- **單案件自動分類 Task (`shipping.document.classify`) 與狀態機補齊**：
  - 擴充 `DocumentStatus` 與 `DocumentStateMachine`：新增 `SKIPPED` 終態（`PARSED -> SKIPPED`，供 `COVER_EMAIL_ONLY` 純轉寄封面信使用）以及 `PENDING_REVIEW -> PARSED` / `EXTRACTING` 合法轉移（供人工重新分類後重抽）
  - 上傳支援 `TargetSchema = "AUTO"`（明確指定類型時直接跳過分類）
  - 規則快篩 + 輕量模型分類（支援辨識「純轉寄封面信 + 附件」情境，不針對單封信混裝多類型做過度複雜化）
  - 低信心／未知案件進 `PENDING_REVIEW`（`CLASSIFICATION_REQUIRED`），提供 `POST /api/documents/{docId}/reclassify` 供人工改選類型並重新抽取
- **前端**：
  - 上傳畫面開放 `.docx` / `.msg` 與 `AUTO` 選項
  - `ReviewWorkspaceComponent` 新增通用 **Structured Block Viewer**（支援 `.docx` 高亮與手動取證）與「重新分類」按鈕

### 3.3 驗收標準
- 餵入一段主表 + 子表的 `CREATE TABLE` DDL，可正確產出草稿 `spec.json` 與對應的輸出 JSON 格式預覽。
- `.docx` 與 `.msg` 測試檔能正確轉為 `DocumentRepresentation` 並完成抽取與證據驗證。
- `AUTO` 上傳能正確自動分流至對應 Schema，低信心件能於 Review UI 改類重抽。

---

## Phase V2-4 — OOG → 新增 DG Booking 端到端隔離導入實戰演練

### 4.1 目標
完整重演你的目標場景：**在 `SI` 與 `OOG` 已運行的狀態下，全程透過「餵入假設的 `DG Booking` Table DDL → 定稿 `spec.json` → 直接進入抽取與寫表」完成導入，實證零核心程式碼改動且彼此完全互不影響。**

### 4.2 預計新增／修改範圍
- **先部署 `OOG_V1 (Draft)`**：
  - 準備假設的 `oog_requests` + `oog_items` Table DDL → 經由 V2-3 的 DDL 工具產出並定稿 `config/schemas/oog_v1/spec.json` + 合成 `.pdf`/`.docx`/`.eml` 測試檔 → 跑通全流程並寫入 `oog_*` 表。
- **再新導入 `DG_BOOKING_V1 (Draft)`（模擬未來新業務導入）**：
  - 準備假設的 `dg_bookings` + `dg_booking_items` Table DDL → 經由 DDL 工具產出並定稿 `config/schemas/dg_booking_v1/spec.json`（設定 `UN\d{4}` 正則、Packing Group 枚舉、`netWeight <= grossWeight` 宣告式規則）→ 註冊至 Registry → 產出合成 `.pdf`/`.docx`/`.eml` 測試檔。
  - **關鍵驗證**：導入 `DG Booking` 過程中，**不修改 `SI`、`OOG` 或核心引擎的任何程式碼**。
- **隔離回歸測試**：
  - 同時跑 `SI_V1`、`OOG_V1`、`DG_BOOKING_V1` 端到端測試，確認三者各自寫入自己的 DB Table、各自於動態 Review UI 正確渲染、指標分開統計且零互相影響；並測試當其中一個類型的設定刻意設錯時，其餘兩個類型依然正常運作。

### 4.3 驗收標準
- `SI_V1`、`OOG_V1`、`DG_BOOKING_V1` 三種文件透過 PDF、Word、Email 各自跑通端到端並精準落入各自專屬 DB Table，且隔離回歸測試全數通過。

---

## Phase V2-5 — Benchmark 考場與訓練資料飛輪工具

### 5.1 目標
建立可按 `targetSchema` 獨立執行的資料匯出與模型比較工具，確保未來把任何一種文件從 `prompt` 模式升級到 `finetuned` 特化模型時，都有公正量尺且能驗證「不影響其他既有類型」。

### 5.2 預計新增／修改範圍
- **Dataset Exporter (`training/export_dataset.py` + 後端匯出端點)**：
  - 依 `targetSchema`、`templateGroup`、`onlyHumanCorrected` 匯出標準 ChatML JSONL（`DerivedText → VerifiedExtractionJson`），其 `system` 標頭必須與 C# `PromptAssemblyService.BuildMinimalSystemHeader(...)` 字元級一致。
- **Grouped Split 工具**：
  - 強制依 `template_group` 切分 Train / Val / Locked Test，杜絕同版型洩漏。
- **Benchmark Harness (`training/run_benchmark.py`)**：
  - 對同一份固定考卷批次評測多個 Model Registry Profiles（透過 `POST /api/tasks/shipping.document.extract/execute` 傳入 `dryRun: true`，不改寫正式狀態機與 Outbox），對比 `llama3.1:latest`、`qwen2.5-coder:7b`、`qwen2.5:7b-instruct` 與未來特化 LoRA。
  - 按 `targetSchema` 分別輸出 Document/Field Exact Match、95% Wilson CI、Evidence 合法率、False Auto-Approval Rate、耗時與 Token 數對照報表。

### 5.3 驗收標準
- 以既有 SI 樣本與 V2-4 合成 OOG / DG Booking 樣本跑通完整評測報表。

---

## Phase V2-6 — 正式 Table DDL 接軌與領域模型特化實驗（待公司正式規格與真實檔案到位）

### 6.1 啟動條件
1. 取得公司既有的正式 `SI` / `OOG` / `DG Booking` Table DDL（與目標 DB 連線設定）。
2. 取得涵蓋多版型的真實歷史文件。

### 6.2 執行步驟
1. **Step 6A（替換正式 Table DDL）**：將假設的 Draft DDL 換成公司真實 Table DDL，透過 V2-3 的 DDL 工具重新定稿各類型 `spec.json`（僅在遇到極特殊跨表／ERP SP 需求時才補局部 Plugin），`maturity` 升格為 `STABLE`。
2. **Step 6B（冷啟動收資料與鎖定考卷）**：以 `prompt` 模式批次處理歷史文件並透過動態 Review UI 人工快審，標記 `template_group`，鎖定各類型獨立的真實 Benchmark。
3. **Step 6C（QLoRA 特化訓練與防退步驗收）**：
   - 依 `Domain_Model_Research_Spec.md` 執行 QLoRA SFT 並匯入 Ollama 註冊至 `Model Registry`（`inferenceMode: "finetuned"`, `promptMode: "minimal"`, `useFewShot: false`）。
   - 用 `run_benchmark.py` 確認新模型在各類型「未見過版型」上達標且**舊類型無退步**後，逐類型於 `Model Registry` 切換上線。

---

## V2 明確排除項目（留待 V3 評估）

- 單封 Email 內混裝多種不同業務文件（SI + DG + OOG 混在一起）之複合拆單
- 語意級 Evidence 驗證（NLI / LLM-as-a-Judge）
- 超長文件分區抽取與跨頁表格合併（Chunk & Merge）
- 主動輪詢信箱排程（IMAP / Microsoft Graph Connector）
- 自動線上重訓與模型熱切換
- Vector Database / Embedding 檢索與 Multi-Agent 自主規劃
