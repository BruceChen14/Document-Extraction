# Domain-native AI Core 規格書（Domain_Native_AI_Core_Spec.md）

> **文件用途：** 定義航運與物流領域 AI 平台的共用核心層（Task Registry、Task Runtime、Model Registry、Execution Context），將既有的 `Document Extraction V1` 重新定位為第一個可被 Runtime 呼叫的標準 Domain Task，並為後續多任務與特化模型研究提供統一執行骨幹。  
> **版本：** V2.0-Draft  
> **日期：** 2026-12-06  
> **關聯文件：**
> - 既有落地任務（保留不動）：`docs/specs/Document_Extraction_V1_Implementation_Spec.md`
> - V2 文件擷取引擎延伸：`docs/specs/Document_Extraction_V2_Spec.md`
> - 領域模型特化研究規格：`docs/specs/Domain_Model_Research_Spec.md`
> - V2 分階段開發計畫：`docs/plans/V2_IMPLEMENTATION_PLAN.md`

---

## 0. 定位與核心設計原則

### 0.1 為什麼需要獨立的 Core 層？

V1 的《異質文件資料擷取系統》已完成端到端閉環（Parser → LLM → Deterministic Validator → Review UI → Outbox → Metrics），但其架構直接面向單一擷取管線（`SI_V1`）。當平台進一步納入：

- 多種文件類型擷取（`SI`、`DG`、`OOG` 及未來 `B/L`、`Invoice` 等）
- 文件自動分類（`shipping.document.classify`）
- 未來非擷取型航運任務（如 `shipping.container.validate`、`shipping.shipment.reconcile`、`shipping.booking.reconcile`）
- 通用 Prompt 模型與微調特化模型（LoRA / SFT）的並存、路由與 A/B 比較

若沒有獨立的 **Domain-native Runtime Core**，每新增一個任務就會複製一套狀態機、模型設定、紀錄格式與呼叫介面，使工程主線與模型研究彼此糾纏。

### 0.2 核心原則（延續 V1 並延伸至 V2）

1. **V1 保留並升格，不推倒重來**：既有 Document Extraction 管線包裝為標準 Domain Task（`shipping.document.extract`），對外相容既有 REST API。
2. **理解與裁決分離（延續 V1 原則）**：無論未來模型多專精，模型只負責「理解、分類與提出候選結果」；C# Deterministic Validator 與業務規則仍是資料進入企業系統的唯一裁決者。
3. **契約優先、設定驅動**：任務定義（Task Definition）、模型綁定（Model Registry）、Schema 規格全部以宣告式設定管理，禁止在核心流程中寫死特定文件類型（如 `SI_V1`）。
4. **推論模式可無痛切換（Prompt ↔ Fine-tuned）**：每個 Task/Schema 在執行期透過 Model Registry 決定要走「長 Prompt + Few-shot」還是「極簡指令 + 特化模型（Zero-shot）」，業務流程完全無感。
5. **執行軌跡可重現（Reproducibility）**：每次任務執行都記錄 `taskId`、`taskVersion`、`modelProfileId`、`modelName`、`inferenceMode`、`promptVersion` 與 `schemaVersion`，支撐後續 Benchmark 與模型比較。

---

## 1. 整體分層架構

```text
+-------------------------------------------------------------------+
| Business Integration Layer                                        |
|  HTTP Upload API / Email Connector / ERP & Dedicated DB Tables    |
+-------------------------------------------------------------------+
                                 |
                                 v
+-------------------------------------------------------------------+
| Domain-native AI Core (本規格定義)                                  |
|  - Task Registry        : 任務契約註冊與版本查詢                     |
|  - Task Runtime / Disp. : 統一執行入口、Execution Context、稽核軌跡  |
|  - Model Registry       : 模型檔案、版本、推論模式與 Task 適用範圍   |
|  - Domain Knowledge API : (P2) 航運主檔與領域知識查詢介面            |
+-------------------------------------------------------------------+
         |                       |                       |
         v                       v                       v
+-----------------+    +-------------------+    +-------------------+
| shipping.       |    | shipping.         |    | Future Tasks      |
| document.       |    | document.         |    | - container.val   |
| classify        |    | extract (V1 → V2) |    | - shipment.recon  |
+-----------------+    +-------------------+    +-------------------+
                                 |
                                 v
+-------------------------------------------------------------------+
| Learning & Evaluation Layer (詳見 Domain_Model_Research_Spec.md)   |
|  Verified Extraction Store / Dataset Exporter / Grouped Benchmark |
+-------------------------------------------------------------------+
```

---

## 2. Task Registry 與 Task Definition 契約

### 2.1 任務命名規範

所有 Domain Task 採用三段式小寫命名：`<domain>.<subdomain>.<action>`。

V2 初期規劃之核心任務清單：

| Task ID | 角色 | 說明 | V2 階段 |
|---|---|---|---|
| `shipping.document.extract` | 核心抽取任務 | 依 `TargetSchema` 執行解析後文件的結構化抽取、證據驗證與覆核閉環（包裝既有 V1 並擴充為多 Schema） | V2-1 / V2-2 |
| `shipping.document.classify` | 自動分類任務 | 依據 `DocumentRepresentation` 前段內容判斷文件類型（`SI_V1` / `OOG_V1` / `DG_BOOKING_V1` / `UNKNOWN`）與信心水準 | V2-3 |
| `shipping.container.validate` | 預留驗證任務 | 獨立貨櫃資訊檢核（ISO 6346、型號、超重檢查） | V3+（僅預留介面） |
| `shipping.shipment.reconcile` | 預留核對任務 | 跨文件比對（如 SI vs DG vs Booking Confirmation） | V3+（僅預留介面） |

### 2.2 宣告式 Task Definition（`config/tasks/*.task.json`）

每個 Task 透過標準 JSON 契約註冊至 `Task Registry`：

```json
{
  "taskId": "shipping.document.extract",
  "version": "2.0",
  "displayName": "Shipping Document Structured Extraction",
  "description": "Extract evidence-backed structured fields from parsed shipping documents.",
  "inputContract": "DocumentRepresentationRef",
  "outputContract": "EvidenceBackedExtractionJson",
  "supportedSchemas": ["SI_V1", "OOG_V1", "DG_BOOKING_V1"],
  "defaultModelProfile": "extract-default-prompt",
  "schemaModelOverrides": {
    "SI_V1": "si-v1-prompt-llama31",
    "OOG_V1": "oog-v1-prompt-llama31",
    "DG_BOOKING_V1": "dg-booking-v1-prompt-llama31"
  },
  "enabled": true
}
```

### 2.3 C# 核心介面設計（位於 `DocExtraction.Application` / 新增 `DomainCore` 命名空間）

```csharp
public sealed record TaskExecutionContext
{
    public required string ExecutionId { get; init; }
    public required string TaskId { get; init; }
    public string? CorrelationId { get; init; }
    public string? DocId { get; init; }
    public string? TargetSchema { get; init; }
    public string? SchemaVersion { get; init; }
    public string? ModelProfileOverride { get; init; }
    /// <summary>
    /// When true (used by Benchmark Harness), executes model inference and deterministic validation
    /// in stateless mode without mutating Document status or enqueuing Outbox messages.
    /// </summary>
    public bool DryRun { get; init; } = false;
    public IReadOnlyDictionary<string, object?> Parameters { get; init; } = new Dictionary<string, object?>();
}

public sealed record TaskExecutionResult
{
    public required string ExecutionId { get; init; }
    public required string TaskId { get; init; }
    public required bool Success { get; init; }
    public string? ModelProfileId { get; init; }
    public string? ResolvedModelName { get; init; }
    public string? InferenceMode { get; init; }
    public long DurationMs { get; init; }
    public string? OutputJson { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

public interface IDomainTaskHandler
{
    string TaskId { get; }
    Task<TaskExecutionResult> ExecuteAsync(TaskExecutionContext context, CancellationToken cancellationToken = default);
}

public interface ITaskRegistry
{
    TaskDefinition? GetTask(string taskId);
    IReadOnlyList<TaskDefinition> ListTasks();
}

public interface ITaskRuntime
{
    Task<TaskExecutionResult> DispatchAsync(TaskExecutionContext context, CancellationToken cancellationToken = default);
}
```

> **設計要點：** 現有 `DocumentsController` 仍保留 `/api/documents/{docId}/extract` 等端點，但內部改委派給 `ITaskRuntime.DispatchAsync(...)`；未來同步開放通用端點 `POST /api/tasks/{taskId}/execute` 供新任務與 Benchmark Harness 呼叫。

---

## 3. Model Registry 設計

Model Registry 是「**從 Prompt-driven 平滑演進到 Fine-tuned 特化模型**」的關鍵控制面。

### 3.1 模型設定契約（`config/models/model_registry.json`）

```json
{
  "registryVersion": "1.0",
  "profiles": [
    {
      "profileId": "si-v1-prompt-llama31",
      "provider": "Ollama",
      "modelName": "llama3.1:latest",
      "modelVersion": "base-8b-q4km",
      "inferenceMode": "prompt",
      "promptMode": "full",
      "promptVersion": "SI_V1_PROMPT_1",
      "useFewShot": true,
      "canonicalSampleLimit": 3,
      "useJsonSchemaFormat": true,
      "temperature": 0.0,
      "contextWindow": 8192,
      "maxOutputTokens": 4096,
      "applicableTasks": ["shipping.document.extract"],
      "applicableSchemas": ["SI_V1"],
      "status": "ACTIVE",
      "notes": "V1 baseline prompt-driven profile"
    },
    {
      "profileId": "shipping-doc-lora-v1",
      "provider": "Ollama",
      "modelName": "shipping-doc-extractor:v1",
      "modelVersion": "qlora-qwen25-7b-v1",
      "inferenceMode": "finetuned",
      "promptMode": "minimal",
      "promptVersion": "MINIMAL_TASK_HEADER_V1",
      "useFewShot": false,
      "canonicalSampleLimit": 0,
      "useJsonSchemaFormat": true,
      "temperature": 0.0,
      "contextWindow": 8192,
      "maxOutputTokens": 4096,
      "applicableTasks": ["shipping.document.extract", "shipping.document.classify"],
      "applicableSchemas": ["SI_V1", "OOG_V1", "DG_BOOKING_V1"],
      "status": "CANDIDATE",
      "notes": "Placeholder profile for future QLoRA specialized model"
    }
  ]
}
```

### 3.2 `inferenceMode` 與 `promptMode` 行為規範

| `inferenceMode` | `promptMode` | `useFewShot` | 系統行為 |
|---|---|---|---|
| `prompt` | `full` | `true`（預設 3） | 載入完整 `config/prompts/{schema}.system.md` + DB `CanonicalSamples` 多輪範例 + `TARGET_DOCUMENT`（V1 既有模式，適合冷啟動收集資料） |
| `prompt` | `zero_shot` | `false` | 載入完整 `system.md`，不注入 Few-shot（用於 Benchmark 控制變因比較） |
| `finetuned` | `minimal` | `false` | 僅送出由共用函式 `BuildMinimalSystemHeader(taskId, targetSchema, schemaVersion)` 產生之極簡任務標頭（固定格式：`TASK=EXTRACT SCHEMA=DG_BOOKING_V1 VERSION=1.0 MODE=EVIDENCE_STRICT`）+ `TARGET_DOCUMENT`，不再以長篇 Prompt 指令控制模型（搭配 Ollama `format` JSON Schema 約束確保語法合法）；訓練資料匯出器必須呼叫完全相同的規則產生 `system` 欄位，杜絕 Train-Serve Skew |

### 3.3 執行軌跡與版本追蹤

每次推論必須把以下欄位持久化至 `documents`（或 `task_executions`）：
- `model_profile_id`（例如 `si-v1-prompt-llama31`）
- `model_name`（例如 `llama3.1:latest` 或 `shipping-doc-extractor:v1`）
- `inference_mode`（`prompt` / `finetuned`）
- `prompt_version`

這讓 `MetricsService` 與 Benchmark 工具能精準分群比較不同模型與推論模式的表現。

---

## 4. State Manager 與資料庫擴充（不破壞 V1 相容性）

在既有 `DocEngineDbContext`（SQLite）上以**純新增欄位／新增資料表**方式擴充：

1. **`documents` 表新增欄位（nullable，向下相容）**：
   - `model_profile_id` (`TEXT(64)`)：實際使用的 Model Registry Profile ID
   - `inference_mode` (`TEXT(32)`)：`prompt` / `finetuned`
   - `verified_extraction_json` (`TEXT`)：人工或自動核准時對應的**未正規化黃金抽取 JSON**（保留 `rawValue`、`status`、`evidence`），作為 SFT/LoRA 與 Benchmark 的標準標註來源
   - `template_group` (`TEXT(128)`)：選填之客戶／船公司版型群組標籤（供 Benchmark 分組切分，避免範本洩漏）
   - `classification_json` (`TEXT`)：若經 `shipping.document.classify` 自動分類，保存分類結果、信心度與判斷依據
2. **新增 `task_executions` 表**：
   - 記錄每一次 `ITaskRuntime.DispatchAsync` 呼叫（`execution_id`, `task_id`, `doc_id`, `target_schema`, `model_profile_id`, `model_name`, `inference_mode`, `is_dry_run`, `status`, `duration_ms`, `prompt_tokens`, `completion_tokens`, `error_code`, `created_at`）。
   - 不取代既有 `document_events`，而是提供跨任務統一的執行觀測紀錄。
3. **新增 `projection_links` 表（控制面冪等追蹤）**：
   - 記錄 `doc_id` ↔ 外部／既有業務 Table 的主鍵對應（`doc_id`, `target_schema`, `target_table`, `target_pk_json`, `projected_at`, `updated_at`），使 Outbox 重試在不要求既有公司表新增 `doc_id` 欄位的情況下仍能安全冪等更新。
4. **既有 SQLite 資料庫升級策略**：
   - V1 的 `DbInitializer` 採用 `EnsureCreatedAsync()`，對於既有已存在的 `doc_engine.db` **不會**自動補欄位或建新表。
   - V2-1 必須改採 EF Core Migration 或啟動時冪等 Schema Upgrade（檢查 `PRAGMA table_info(documents)` 執行安全 `ALTER TABLE ADD COLUMN` 與 `CREATE TABLE IF NOT EXISTS`），確保既有 V1 資料零遺失升級。
5. **狀態機擴充（`DocumentStateMachine`）**：
   - 新增 `DocumentStatus.SKIPPED`（供 `COVER_EMAIL_ONLY` 純轉寄封面信使用：`PARSED -> SKIPPED`）。
   - 新增 `PENDING_REVIEW -> PARSED`（及 `PENDING_REVIEW -> EXTRACTING`）合法轉移，支援人工於覆核畫面修正分類（Reclassify）後重新執行抽取。

---

## 5. Domain Knowledge 預留介面（P2）

將 V1 的 `IMasterDataService`（目前僅有 `LookupPort` 與 `LookupContainerType`）逐步演進為可擴充的 `IDomainKnowledgeProvider`：
- 保留既有 Port（UN/LOCODE）與 ISO Container Type 查詢。
- 預留按領域字典鍵值查詢的泛用介面（例如 `LookupAsync(string dictionaryName, string rawValue)`），供後續掛載：
  - `un_numbers`（UN 編號與正式運輸名稱）
  - `imdg_classes`（危險品分類 1～9 類）
  - `packing_groups`（I / II / III）
  - `special_equipment_types`（OOG 常用 Flat Rack / Open Top 代碼）
- V2 初期仍維持本機 JSON 檔案為主，不引入向量資料庫。

---

## 6. Core 層 Out of Scope（V2 刻意不做）

以下項目明確排除於 V2 Core 之外，避免過度工程化：
- 多 Agent 自主規劃與 Tool-Calling Loop（任務編排維持確定性工作流）。
- 分散式任務佇列 / Kubernetes / 多節點 Worker Lease。
- 線上自動重訓與模型熱切換（模型版本切換須經 Benchmark 驗收並手動更新 `model_registry.json`）。
- Vector Database 與語意檢索（RAG）。
