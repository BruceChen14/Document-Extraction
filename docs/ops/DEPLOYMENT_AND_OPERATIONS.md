# DocExtraction V1 — 部署與維運操作手冊 (Deployment & Operations Guide)

> **版本：** V1.0  
> **架構：** C# (.NET 8) Orchestrator + Python (PyMuPDF / PaddleOCR 3.3.2) Parser + Local Ollama LLM + SQLite (WAL) + Angular 21 Review Console  
> **規格依據：** `docs/specs/Document_Extraction_V1_Implementation_Spec.md`

---

## 1. 系統前置需求 (Prerequisites)

| 元件 | 最低／已驗證版本 | 備註 |
|---|---|---|
| **.NET SDK** | `.NET 8.0.428` (LTS) | 本機安裝於 `%LOCALAPPDATA%\Microsoft\dotnet`，若系統同時存在 .NET 6，請確保 .NET 8 位於 `PATH` 最前方 |
| **Python / Conda** | Python `3.12.12` (`ocr_312` env) | 需含 `PyMuPDF`, `PaddlePaddle 3.0.0`, `PaddleOCR 3.3.2`, `Pydantic 2.12+`, `OpenCV`；本機離線模型位於 `%USERPROFILE%\.paddlex\official_models` |
| **Ollama** | `v0.17.7+` | 預設監聽 `http://localhost:11434`；本機已驗證模型：`llama3.1:latest` (預設)、`qwen2.5-coder:7b` |
| **Node.js / Angular** | Node `22+` / Angular `21.1.4` | 用於建置或啟動 Evidence Review UI |
| **SQLite** | 內建於 EF Core SQLite | 自動建立 `data/doc_engine.db` 並啟用 `WAL` 模式與 `PRAGMA foreign_keys = ON` |

---

## 2. 環境設定與版本化資產

所有設定集中管理於 `backend/src/DocExtraction.Api/appsettings.json`，並可透過環境變數覆寫（完整變數範本見根目錄 `.env.example`，**切勿將真實 Secret 或客戶文件提交至 Git**）。

### 核心設定檔目錄 (`/config`)
- `config/schemas/si_v1.schema.json`：`SI_V1` Extraction JSON Schema 契約。
- `config/schemas/si_v1.rules.json`：確定性驗證規則（Required/Optional 欄位與可開關跨欄位規則，不硬編碼未確認規則）。
- `config/prompts/si_v1.system.md`：版本化 System Prompt。
- `config/canonical_samples/si_v1.samples.json`：Canonical Few-Shot 初始種子樣本（API 啟動時自動載入 SQLite）。
- `config/master_data/ports.json`：UN/LOCODE 港口對照主檔（擴充港口請更新此檔並重啟 API）。
- `config/master_data/container_types.json`：ISO 貨櫃型號對照主檔。

### 執行期資料目錄 (`/data` — 已列於 `.gitignore`)
- `data/doc_engine.db`：SQLite 主資料庫（含 `documents`, `document_events`, `canonical_samples`, `review_audit`, `outbox_messages`）。
- `data/raw/`：依 SHA-256 內容尋址保存之原始檔案（系統不得無故自動刪除）。
- `data/representations/`：Python Parser 輸出之 `DocumentRepresentation` JSON。
- `data/derived/`：送給 LLM 之 `DerivedText` 留存。
- `data/review_drafts/`：人工覆核中的暫存工作副本（絕不覆寫原始 `draft_json`）。
- `data/exports/`：`FileOutputAdapter` 匯出之標準化 Final JSON（當 `Output:Mode = "FILE"`）。

---

## 3. 啟動順序 (Startup Guide)

### Step 1：確認 Ollama 服務就緒
```powershell
ollama list
# 確認 llama3.1:latest 或 qwen2.5-coder:7b 存在，且 http://localhost:11434 可連線
```

### Step 2：啟動 C# Backend API + Single Serialized Outbox Dispatcher
```powershell
cd "d:\Document Extraction\backend\src\DocExtraction.Api"
$env:PATH = "$env:LOCALAPPDATA\Microsoft\dotnet;$env:PATH"
dotnet run --urls "http://127.0.0.1:5106"
```
- 啟動時自動執行 `DbInitializer` 建立資料表、啟用 SQLite WAL，並匯入 `CanonicalSampleSeeder`。
- Swagger UI：`http://127.0.0.1:5106/swagger/index.html`
- Health Check：`GET http://127.0.0.1:5106/api/health`（回傳同時附帶 `X-Correlation-ID` Header）

### Step 3：啟動 Angular 21 Evidence Review Console
```powershell
cd "d:\Document Extraction\frontend"
npm install   # 首次執行
npm start     # 預設監聽 http://localhost:4200，透過 proxy.conf.json 轉發 /api -> http://127.0.0.1:5106
```
- **Review Queue**：`http://localhost:4200/reviews`
- **Documents（上傳與流程控制）**：`http://localhost:4200/documents`
- **Metrics & Quality Baseline（指標與抽樣稽核）**：`http://localhost:4200/metrics`

---

## 4. 驗證與測試指令 (Verification & Tests)

> **Windows 提醒**：若已開啟 `dotnet run`（預設使用 `Debug`），請以 `-c Release` 執行 `dotnet test`，避免鎖定 `bin/Debug/DocExtraction.Api.exe`。

```powershell
# 1. Python Parser 測試（含真實 PaddleOCR 3.3.2）
$env:PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK="True"
$env:DISABLE_MODEL_SOURCE_CHECK="True"
& "C:\Users\chen0205\anaconda3\envs\ocr_312\python.exe" -m unittest discover -s "parser/tests" -p "test_*.py" -v

# 2. C# 單元測試（狀態機、Validator、ISO 6346、WeightParser、Outbox、Metrics/Wilson CI）
$env:PATH = "$env:LOCALAPPDATA\Microsoft\dotnet;$env:PATH"
dotnet test "backend\tests\DocExtraction.Tests.Unit\DocExtraction.Tests.Unit.csproj" -c Release

# 3. C# 整合與端到端測試（含真實 Ollama、Outbox 派送、Dead Letter 重試、Metrics E2E）
dotnet test "backend\tests\DocExtraction.Tests.Integration\DocExtraction.Tests.Integration.csproj" -c Release

# 4. Angular 建置與單元測試
cd frontend
npm run build
npm test -- --watch=false
```

---

## 5. 日常維運與異常排除 (Operations & Troubleshooting)

### 5.1 Outbox 派送失敗與 Dead Letter 恢復
- 背景 `OutboxDispatcherBackgroundService` 每 `PollIntervalSeconds`（預設 3 秒）單執行緒輪詢一次。
- 若下游故障，Outbox 依 `BackoffSeconds`（預設 `10s, 30s, 120s, 600s, 1800s`）自動重試，超過 `RetryLimit`（預設 5）進入 `DEAD_LETTER`。
- **排查方式**：
  1. 查詢異常清單：`GET /api/outbox?status=DEAD_LETTER` 或在前端文件詳情頁查看 **Outbox / Output** 分頁與紅色警示橫幅。
  2. 排除下游問題（磁碟權限或目標 HTTP API 恢復）後，呼叫 `POST /api/outbox/{id}/retry` 或點擊 UI **Retry** 按鈕重置為 `PENDING`。
  3. 需要立即派送時可呼叫 `POST /api/outbox/dispatch-now` 或點擊 **Dispatch Due Now**。

### 5.2 切換為下游 HTTP API 輸出
將 `appsettings.json`（或環境變數）修改如下後重啟 API：
```json
"Output": {
  "Mode": "HTTP",
  "HttpEndpointUrl": "https://your-internal-erp.example/api/si/import",
  "HttpTimeoutSeconds": 30,
  "RetryLimit": 5
}
```
系統會以 `POST` 傳送 `FinalJson` 並帶入 `Idempotency-Key: <dispatchKey>` Header，確保重試具備冪等性。

### 5.3 常見問題排除 (Troubleshooting)
1. **Swagger 顯示舊畫面或無法渲染**：請改用 `http://127.0.0.1:5106/swagger/index.html` 並強制重新整理（`Ctrl+Shift+R`），避開瀏覽器對 `localhost` 舊快取。
2. **Ollama 逾時（`LLM_TIMEOUT`）**：確認 `LLM:ContextWindow` 維持在 `8192`（避免過大造成 VRAM 外溢），並檢查 `ollama ps` 是否載入於 GPU。
3. **PaddleOCR 嘗試聯網或啟動報錯**：確認 `Parser:PythonExecutable` 指向 `ocr_312` 環境，且 `PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK=True` 已設定（`PythonDocumentParserClient` 呼叫子行程時亦會自動注入）。
4. **檔案解析失敗（`PROCESSING_FAILED`）**：透過 `GET /api/documents/{docId}` 檢查 `errorStage` 與 `processingError`；修復後可呼叫 `POST /api/documents/{docId}/retry`（若已解析完成但擷取失敗，會直接從 Extraction 階段重跑，不重複 OCR）。
5. **Auto-Approval Precision 顯示「樣本不足」**：屬正常統計保護機制（Spec 13.2）。請定期於 `/metrics` 頁面進行 5% 自動放行抽樣稽核，累積滿 20 筆以上後 95% Wilson CI 才具備基礎統計參考力。

---

## 6. 安全性檢查清單 (Security Checklist — Spec 16)

- [x] 原始檔案與 `DocumentRepresentation` 僅保存於內網／本機 `./data`，前端只能透過 `/api/documents/{docId}/source` 安全串流存取。
- [x] 檔案存取與匯出皆含 Path Traversal 檢查（`LocalFileStorageService`、`FileOutputAdapter`）。
- [x] Email HTML 經安全 Sanitization 後才送至前端預覽。
- [x] LLM 僅能讀取隔離後之 `DerivedText`，不具備檔案系統、Shell、DB 或外部網路工具權限。
- [x] 人工核准一律重新執行後端 C# 確定性驗證（絕不盲信前端送來的 JSON），且絕不覆寫原始 `draft_json`。
- [x] 每筆請求皆附帶 `X-Correlation-ID` 追蹤標頭，且不於一般 Log 輸出客戶全文或任何 Secret。
