# 異質文件資料擷取系統 V2 — 多文件類型、DDL 導入與隔離架構規格（Document_Extraction_V2_Spec.md）

> **文件用途：** 在保留 V1 端到端核心原則的前提下，將系統升級為可同時承載多種航運文件類型（`SI`、`OOG`、`DG Booking` 及未來新類型）的模組化平台，實現 **「餵入既有 Table DDL → 流程與人工定稿輸出 JSON 格式 → 進入既有抽取閉環 → 寫入各自 DB Table 且互不影響」** 的目標工作流。  
> **版本：** V2.1-Draft  
> **日期：** 2026-12-07  
> **業務前置共識：**
> 1. 企業端針對 `SI`、`DG`、`OOG` 等業務皆已有既有的 DB Table（目前開發階段先以假設 Table DDL 驗證整套機制，正式 DDL 到位後直接匯入替換）。
> 2. 不同業務類型（如 `SI`、`DG`、`OOG`）實務上**不會混裝在同一份文件或同一封信件中**，分類與處理以單一案件為主（僅需處理「正文為簡短轉寄語、實際內容在附件」的常見郵件情境）。
>
> **關聯文件：**
> - V1 基準規格：`docs/specs/Document_Extraction_V1_Implementation_Spec.md`
> - Domain-native Core 規格：`docs/specs/Domain_Native_AI_Core_Spec.md`
> - 模型特化研究規格：`docs/specs/Domain_Model_Research_Spec.md`
> - V2 分階段開發計畫：`docs/plans/V2_IMPLEMENTATION_PLAN.md`

---

## 1. 終極導入工作流（以既有 OOG + 新增 DG Booking 為例）

當平台已運行 `OOG`，現在要新導入 `DG Booking` 時，標準流程為以下 4 步：

```text
[Step 1] 餵入既有 Table DDL（支援單表或主表 + 子表 CREATE TABLE）
              │
              ▼  DDL Onboarding Generator（自動解析表/欄位/型別/NOT NULL/主外鍵）
[Step 2] 流程自動產出草稿 Schema Pack → 人工定稿「輸出 JSON 格式、欄位語意與 DB 欄位對應」
              │   （勾除系統欄位如 create_time、補上語意說明、必填與單位規則）
              ▼  註冊至 Schema Registry（零核心程式碼改動）
[Step 3] 進入標準抽取閉環（細節同 V1：Upload → Parse → Extract → Validate → Review UI → Outbox DB Write）
              │
              ▼
[Step 4] OOG 與 DG Booking 共存於同一平台，設定、驗證、UI、DB 寫入、Model Profile 彼此完全隔離、互不影響
```

---

## 2. V1 → V2 關鍵斷點盤點與升級目標

| 面向 | V1 現況 | V2 升級目標 |
|---|---|---|
| 支援文件類型 | `DocumentIngestionService` 寫死只接受 `SI_V1` | 由 `Schema Registry` 動態管理各類型獨立 Schema Pack（目錄隔離） |
| 新類型導入方式 | 需手寫多份 JSON 並修改多支 C# 與 Angular 檔案 | 提供 **DDL Onboarding Generator**：餵入 `CREATE TABLE` DDL → 產出草稿 → 人工定稿 JSON 格式與 Mapping → 註冊即用 |
| 檔案格式 | `.pdf`、`.eml`、圖片（`.msg` 僅列舉未實作） | 新增 `.docx` 與 `.msg` 解析，統一輸出至 `DocumentRepresentation` |
| 類型辨識 | 上傳時必須明確指定 `TargetSchema` | 支援 `TargetSchema = "AUTO"`，由 `shipping.document.classify` 判斷單一案件類型（並可識別純轉寄封面信） |
| 驗證與寫入複雜度 | `DeterministicValidator` 寫死 SI；僅輸出 JSON/HTTP | 採**分級擴充**：簡單/標準型走「宣告式規則 + 通用 DB Writer（免寫程式）」；複雜型局部掛載專屬 `Validator` / `ProjectionHandler` Plugin |
| 人工覆核 UI | `ReviewWorkspaceComponent` 寫死 SI 表單 | 依該類型規格動態渲染主欄位群組與多組子表格，新增類型零前端改動 |
| 稽核與指標 | `BuildFieldDiffAudits` 與 `MetricsComparisonHelper` 寫死 SI | 依 Schema 動態遍歷比對，支援按 `target_schema` 獨立統計 |

---

## 3. 新類型導入機制：DDL → 輸出 JSON 格式定稿（Step 1 & Step 2）

### 3.1 為什麼要「自動草擬 + 人工定稿」，而不是全自動 1:1 照抄 Table？

不同業務 Table 的結構與複雜度差異大（單表、一主一子、一主多子；欄位可能是縮寫如 `HZ_CLS_CD`、`SHPR_ADDR1~3`；單一文件欄位 `"18,500 KGS"` 可能需要拆進 `GR_WT` + `WT_UNIT` 兩欄；且 DB Table 含 `CREATE_USER`、`SEQ_NO` 等非文件欄位）。

因此導入採 **兩階段協作**：

1. **階段一：餵入 Table DDL 自動產草稿（`POST /api/schemas/draft-from-ddl` 或 CLI 工具）**
   - 支援貼入一張或多張 `CREATE TABLE` DDL（涵蓋常見 SQLite / SQL Server / PostgreSQL 語法）。
   - 解析器抽出：表名、欄位名、SQL 型別、是否 `NOT NULL`、主鍵／外鍵（推斷主表與子表關係）。
   - 自動過濾常見系統欄位（`created_at`, `updated_at`, `create_user`, `mod_user`, `row_version` 等，可人工勾回）。
   - 自動產生一份**獨立資料夾的草稿 Schema Pack**（`config/schemas/<doc_type>/`）：
     - `spec.json`：**單一事實來源**（定義輸出 JSON 格式、欄位語意描述、必填與內建驗證規則、UI 顯示標籤、以及 JSON → DB Table/Column Mapping）
     - 系統可由 `spec.json` **自動衍生** LLM 用的嚴格 `extraction.schema.json`（幫每個欄位包上 `rawValue / status / evidence`）與前端渲染用的 UI 結構。
2. **階段二：人工定稿輸出 JSON 格式與規則**
   - 確認或修改每個 JSON 欄位名稱與說明（例如把 `hz_cls_cd` 整理成模型易懂的 `imdgClass` + 說明 `"IMDG hazard class 1-9"`）。
   - 調整巢狀／子表結構（例如確認 `dgItems` 對應子表 `dg_booking_items`）。
   - 勾選內建宣告式規則（必填、正則、枚舉、重量/尺寸/溫度/日期轉換、主檔查表、欄位大小比較等）。
   - 確認完畢後將狀態設為啟用（`enabled: true`）即可進入 Step 3 抽取。

### 3.2 獨立目錄結構與 `spec.json` 契約（確保互不影響）

每種文件類型各自擁有獨立目錄，**修改任一類型絕不會影響其他類型**：

```text
config/
  schemas/
    schema_registry.json
    si_v1/
      spec.json              # SI 欄位契約、規則、UI 與 DB 對應
      system.md              # (Prompt 模式用) 系統提示詞
      samples.json           # (Prompt 模式用) Canonical Samples
    oog_v1/
      spec.json              # OOG 欄位契約（開發期為 Draft，正式 DDL 到位即替換）
      source.ddl.sql         # 留存原始匯入的 Table DDL 以利溯源
      system.md
      samples.json
    dg_booking_v1/
      spec.json              # DG Booking 欄位契約（開發期為 Draft，正式 DDL 到位即替換）
      source.ddl.sql
      system.md
      samples.json
```

`spec.json` 範例結構（兼具「乾淨的輸出 JSON 契約」與「DB Table Mapping」）：

```json
{
  "targetSchema": "DG_BOOKING_V1",
  "schemaVersion": "1.0",
  "displayName": "DG Booking",
  "maturity": "DRAFT",
  "modelProfileOverride": null,
  "validatorPlugin": null,
  "projectionPlugin": null,
  "header": {
    "targetTable": "dg_bookings",
    "primaryKey": {
      "column": "id",
      "strategy": "AUTO_INCREMENT"
    },
    "idempotencyColumn": null,
    "constantColumns": {
      "data_source": "DOC_EXTRACT",
      "create_user": "SYSTEM_AI",
      "created_at": "$UTC_NOW"
    },
    "fields": [
      {
        "key": "bookingNo",
        "label": "Booking No.",
        "description": "Carrier booking reference number.",
        "dataType": "string",
        "required": true,
        "column": "booking_no"
      },
      {
        "key": "shipper",
        "label": "Shipper",
        "description": "Shipper company name.",
        "dataType": "string",
        "required": true,
        "column": "shipper_name"
      },
      {
        "key": "emergencyContact",
        "label": "24h Emergency Contact",
        "description": "24-hour emergency response contact name or phone.",
        "dataType": "string",
        "required": true,
        "column": "emergency_contact"
      }
    ]
  },
  "childGroups": [
    {
      "key": "dgItems",
      "label": "Dangerous Goods Items",
      "targetTable": "dg_booking_items",
      "foreignKeyColumn": "booking_id",
      "parentKeySource": "HEADER_PK",
      "lineNoColumn": "line_no",
      "required": true,
      "fields": [
        {
          "key": "unNumber",
          "label": "UN No.",
          "description": "4-digit UN number e.g. UN 1993.",
          "dataType": "string",
          "regex": "^(UN)?\\s*\\d{4}$",
          "required": true,
          "column": "un_number"
        },
        {
          "key": "imdgClass",
          "label": "IMDG Class",
          "dataType": "string",
          "required": true,
          "column": "imdg_class"
        },
        {
          "key": "packingGroup",
          "label": "Packing Group",
          "dataType": "enum",
          "allowedValues": ["I", "II", "III"],
          "required": false,
          "column": "packing_group"
        },
        {
          "key": "flashPoint",
          "label": "Flash Point",
          "dataType": "temperature_c",
          "required": false,
          "column": "flash_point_c"
        },
        {
          "key": "grossWeight",
          "label": "Gross Weight",
          "dataType": "weight_kg",
          "required": false,
          "column": "gross_weight_kg",
          "rawColumn": "gross_weight_raw"
        },
        {
          "key": "netWeight",
          "label": "Net Weight",
          "dataType": "weight_kg",
          "required": false,
          "column": "net_weight_kg"
        }
      ],
      "rowRules": [
        { "type": "LTE", "left": "netWeight", "right": "grossWeight", "message": "Net weight must not exceed gross weight." }
      ]
    }
  ]
}
```

### 3.3 統一抽取契約規範（所有類型共用，確保 Step 3 細節與現行一致）

由 `spec.json` 自動生成的 LLM 抽取契約，一律維持 V1 的證據封裝格式：
- 每個欄位皆為 `{ "rawValue": string | null, "status": "PRESENT" | "NOT_FOUND" | "UNREADABLE" | "AMBIGUOUS", "evidence": [{ "blockId": string, "quote": string }], "origin"?: "MODEL" | "MANUAL" }`
- 每個 `childGroups` 皆為 `{ "status": ..., "items": [ { ... } ], "evidence": [...] }`

---

## 4. 驗證與 DB 寫入：依複雜度分級（免寫程式 vs 局部外掛）

為了解決「每種文件複雜度不同」，驗證層與 DB 寫入層都採 **「通用引擎處理 80% 標準情境 + 專屬外掛處理 20% 複雜特例」**：

### 4.1 驗證引擎（兩層 + 內建積木）

1. **共用確定性驗證核心（Layer 1～4，所有類型自動套用）**：
   - Layer 1：依 `spec.json` 衍生結構檢查 JSON 合法性與未知屬性。
   - Layer 2：四態 `status` 一致性（`PRESENT` / `NOT_FOUND` / `UNREADABLE` / `AMBIGUOUS`）。
   - Layer 3：沿用 `EvidenceIntegrityValidator` 驗證 `blockId` 存在、`quote` 一致性與子表同列對齊（Row Alignment）。
   - Layer 4：依 `spec.json` 的 `required` 檢查必填欄位。
2. **內建宣告式規則與型別正規化（Layer 5a，零 C# 程式碼即可使用）**：
   - 內建解析與檢核積木：`string`、`number`、`date`、`enum`、`regex`、`weight_kg`（重用既有 `WeightParser`）、`dimension_cm`、`temperature_c`、`master_data:<字典名>`、列內比較（如 `LTE`：`netWeight <= grossWeight`）與條件必填（如 `requiredWhen`：`imdgClass == "3"` 時 `flashPoint` 必填）。
3. **可選專屬業務外掛（Layer 5b～6，`IDocumentTypeValidator`）**：
   - 僅當某類型有特殊演算法或跨欄位複雜邏輯時才需撰寫（並在 `spec.json` 的 `validatorPlugin` 指定 key），例如 `SiV1Validator` 的 ISO 6346 貨櫃檢核碼與總重加總比對。

### 4.2 DB Table 寫入層（Outbox Router + 通用 SQL Writer + 專屬外掛）

核准（`AUTO_APPROVED` / `HUMAN_APPROVED`）後，透過既有 Transactional Outbox 觸發 `IOutputRouter`：

1. **標準模式：`GenericTableProjectionHandler`（零 C# 程式碼）**
   - 直接讀取 `spec.json` 中的 `header.targetTable`、`primaryKey`、`constantColumns`（寫入時自動補上的系統預設值，如 `$UTC_NOW`、`"DOC_EXTRACT"`）、`childGroups[].targetTable`（支援 `parentKeySource: "HEADER_PK"` 或 `"DOC_ID"` 將主表剛產生之自增主鍵傳入子表外鍵）與各欄位 `column` / `rawColumn` 對應。
   - **雙軌冪等策略（不強迫既有公司表加欄位）**：
     - 若目標表有設定 `idempotencyColumn`（例如 `doc_id`）：直接以該欄位執行交易式 `UPSERT`。
     - 若公司既有業務表無 `doc_id`（主鍵為自增 ID 或既有業務鍵）：透過控制面 DB 的 **`projection_links` 表**（紀錄 `doc_id` ↔ `target_table` + `target_pk_json`）追蹤已寫入之紀錄；Outbox 重試時查表即可安全 `UPDATE` 主表並重建子表，零重複寫入且無需修改公司既有表結構。
   - 對所有表名與欄位名做嚴格白名單識別字驗證（杜絕 SQL Injection），並支援獨立連線字串 `BusinessDbConnection`，方便日後切換至外部 SQL Server / PostgreSQL 業務資料庫。
2. **進階外掛模式：專屬 `ITableProjectionHandler`（選配）**
   - 若某既有業務表為三層以上複雜關聯、需先查外部主檔補外鍵、或規定必須透過既有 ERP Stored Procedure / API 寫入，只需在 `spec.json` 設定 `projectionPlugin`，撰寫一支獨立的 Handler 即可，完全不影響其他類型。
3. **既有輸出保留**：`FileOutputAdapter`（匯出 JSON）與 `HttpOutputAdapter` 維持可選並存。

---

## 5. 多類型隔離保證（Step 4：灌在一起互不影響）

為確保導入新類型（如 `DG Booking`）或修改其規格時，**絕對不影響已上線的 `OOG` / `SI`**：

1. **設定與檔案隔離**：每種類型擁有獨立 `config/schemas/<doc_type>/` 資料夾；Schema Registry 採獨立載入與啟動檢查（單一類型設定異常僅標記該類型不可用並告警，不拖垮其他已啟用類型）。
2. **驗證與寫入隔離**：各類型外掛透過 Keyed Registry 依 `TargetSchema` 動態解析，彼此無共用靜態欄位或共享狀態。
3. **資料表隔離**：
   - 控制面共用（`documents`、`document_events`、`review_audit`、`outbox_messages`、`task_executions`），全面以 `target_schema` 索引區隔查詢與指標。
   - 資料面完全獨立：各自寫入自己的業務 Table（如 `si_*`、`oog_*`、`dg_booking_*`）。
4. **模型演進隔離**：
   - `Model Registry` 支援依 `TargetSchema` 各自指定 Profile：例如 `OOG` 已累積足夠資料並切換至 `finetuned` 特化模型，新導入的 `DG Booking` 仍可安心先跑 `prompt` 模式收集資料，互不干擾。
   - 未來若將多類型合併訓練至單一多任務 LoRA 模型，必須通過各類型獨立的 Locked Benchmark 驗收，確認無災難性遺忘後才允許切版。

---

## 6. 多格式輸入與單案件自動分類

### 6.1 多格式 Parser 擴充（PDF / Word / Email）

- `SourceType` 新增：`DOCX`。
- Python `parser/` 新增：
  - `docx_parser.py`（`python-docx`）：依閱讀順序輸出段落（`W_B001`）與表格儲存格（`W_T1_R1_C1`），`source_method: "DOCX_NATIVE"`。
  - `msg_parser.py`（`extract-msg`）：解析 Outlook `.msg`，輸出與 `.eml` 一致的 `EmailRepresentation` + 抽出附件。
- 前端覆核針對 `.docx` 提供通用的 **Structured Block Viewer**（段落與表格檢視＋點選高亮與手動取證）。

### 6.2 單案件自動分類（`shipping.document.classify`）

因實務上不同類型（SI / DG / OOG）不會混裝在同一封信件內，分類流程保持簡潔：
- 上傳時支援明確指定 `TargetSchema`，或傳入 `TargetSchema = "AUTO"`。
- 若為 `AUTO`：在 `PARSED` 後由 `shipping.document.classify` 執行「關鍵字規則快篩 + 輕量模型分類（僅看前段 blocks）」。
- 若 Email 正文僅為簡短轉寄語（`COVER_EMAIL_ONLY`）且真正文件在附件，將母信件轉入 `DocumentStatus.SKIPPED`（避免永遠停在待處理清單），並將附件送入分類／抽取流程。
- 低信心或 `UNKNOWN` 案件進 `PENDING_REVIEW`（`CLASSIFICATION_REQUIRED`），由人工在覆核畫面改選類型後，透過新增的合法狀態轉移（`PENDING_REVIEW -> PARSED` / `EXTRACTING`）一鍵重新抽取。

---

## 7. 前端 Review Workspace 與 Onboarding UI

1. **動態覆核工作台**：[review-workspace.component.ts](file:///d:/Document%20Extraction/frontend/src/app/features/review-workspace/review-workspace.component.ts) 依 `GET /api/schemas/{targetSchema}` 動態渲染主表單區塊與任意數量的重複子表（`childGroups`），新增任何類型均不需修改前端表單程式。
2. **上傳與篩選頁**：[document-list.component.ts](file:///d:/Document%20Extraction/frontend/src/app/features/document-list/document-list.component.ts) 動態載入所有已啟用 Schema 作為下拉選單（含 `AUTO`）與列表篩選器，開放 `.docx` / `.msg` 上傳。
3. **DDL 匯入輔助端點／頁面**：提供 `POST /api/schemas/draft-from-ddl`（輸入 `CREATE TABLE` DDL → 回傳草稿 `spec.json` 與衍生的 JSON Format 預覽），加速 Step 1 → Step 2 定稿。
