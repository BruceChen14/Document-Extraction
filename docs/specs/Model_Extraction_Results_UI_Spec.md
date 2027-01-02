# 模型擷取結果檢視介面規格與部署手冊（Table-Driven UI + GitHub Pages）

- **版本：** V2.6（含 `v6` 多模型並排比較與進階篩選）
- **適用分支：** `main`（自 `v2` 合併）
- **前端公開網址（GitHub Pages）：** `https://brucechen14.github.io/Document-Extraction/`
- **後端運行位置：** 本機 PC（C# .NET 8 API + SQLite + 本機 Ollama / HF 模型推論，不部署至雲端）

---

## 1. 架構總覽（前端發佈 GitHub Pages × 後端保留本機 PC）

為了兼顧「可隨時透過瀏覽器檢視模型擷取結果」與「企業敏感文件、SQLite 資料庫與 GPU 推論模型完全留在個人 PC」兩項需求，本介面採用 **靜態前端分離架構**：

```mermaid
flowchart LR
    User["瀏覽器<br/>(本機或遠端裝置)"] -->|"HTTPS 靜態頁面"| GHP["GitHub Pages<br/>https://brucechen14.github.io/Document-Extraction/<br/>(Angular 21 SPA · Hash Routing)"]
    GHP -.->|"模式 A：本機直連 (CORS + PNA)<br/>http://127.0.0.1:5106/api"| API["本機 PC C# .NET 8 Backend<br/>DocExtraction.Api (:5106)"]
    GHP -.->|"模式 B：跨裝置 Tunnel<br/>https://xxxx.ngrok-free.app/api"| Tunnel["ngrok / Cloudflare Tunnel<br/>(執行於本機 PC)"]
    Tunnel --> API
    API --> DB["SQLite (doc_engine.db)<br/>documents + 業務 Table"]
    API --> LLM["本機模型推論<br/>Ollama (:11434) / HF Server (:11435)"]
```

### 資安與隔離保證
- 本倉庫（`BruceChen14/Document-Extraction`）僅包含程式碼、設定檔與文件；`data/`、`*.db`、`DG testing/` 與模型權重皆列入 `.gitignore`，**不會上傳任何真實客戶信件或資料庫至 GitHub**。
- 所有文件解析、模型推論與 SQLite 業務表查詢皆於本機 PC 執行。

---

## 2. Table 欄位定義驅動設計（DDL + `spec.json`）

前端不寫死任何特定文件類型的表單欄位，而是由後端 `ExtractionResultViewService` 動態融合兩份來源：

1. **SQLite 實體表結構（`PRAGMA table_info("<TABLE_NAME>")`）**：取得官方 DDL 的真實欄位順序、SQL 型別（`INTEGER`、`REAL`、`TEXT`）、主鍵（`PK`）與 `NOT NULL` 限制（所有表名與欄位名皆經過 `GenericTableProjectionHandler.ValidateIdentifier` 白名單驗證，杜絕 SQL Injection）。
2. **Schema 規格檔（`config/schemas/<pack>/spec.json`）**：補上欄位對應的 `fieldKey`、業務顯示名稱（`label`）、說明（`description`）、型別（`dataType`）、必填旗標（`required`）、外鍵（`foreignKeyColumn`）、序號欄（`lineNoColumn`）與系統常數欄（`constantColumns`）。

### 已支援之 Schema 與業務資料表對照

| Target Schema | Header Table | Child Tables | 說明 |
|---|---|---|---|
| **`DG_REQUEST_V1`** | `POWER_AUTOMATE_DGREQUEST_HEADER` | `POWER_AUTOMATE_DGREQUEST_VOYAGE`<br/>`POWER_AUTOMATE_DGREQUEST_CONTAINER`<br/>`POWER_AUTOMATE_DGREQUEST_GOODS`<br/>`POWER_AUTOMATE_DGREQUEST_SEGGROUP` | 正式 DG Request RPA 5 張關聯表（含 37 欄 Goods 定義） |
| **`SI_V1`** | `si_headers` | `si_containers` | Shipping Instruction V1 主表與貨櫃明細表 |
| **`OOG_V1`** | `oog_requests` | `oog_items` | Out-of-Gauge 特種櫃申請主表與尺寸重量明細表 |
| **`DG_BOOKING_V1`** | `dg_bookings` | `dg_booking_items` | DG Booking 訂艙主表與危險品明細表 |

> 若日後透過 DDL Onboarding 新增其他業務表並註冊至 `schema_registry.json`，本介面會自動依新 Table 欄位定義呈現，無需修改前端程式碼。

---

## 3. 新增後端 API 契約（`/api/extraction-results`）

### 3.1 `GET /api/extraction-results`
查詢所有文件與其模型擷取摘要，支援多維度篩選：
- Query 參數：`targetSchema`、`status`、`modelProfileId`、`search`（可搜尋 Doc ID、檔名、模型名稱、版型、Header 關鍵欄位值如 `REQUEST_REF`）、`onlyWithResults`（預設 `false`，前端預設勾選 `true`）、`page`、`pageSize`。
- 回傳：每筆文件之模型資訊、是否有 `Draft` / `Final` / `ProjectedDB`、Header 前 4 欄預覽（以 SQL 欄位名為 Key）與各 Child Group 筆數。

### 3.2 `GET /api/extraction-results/{docId}`
回傳單一文件的 **Table 欄位定義完整檢視資料**（`TableDrivenExtractionResultResponse`）：
- `tables[]`：依序包含 1 張 `HEADER` 表與 N 張 `CHILD` 表，每張表內含：
  - `columns[]`：完整欄位字典（`columnName`、`sqlType`、`fieldKey`、`label`、`required`、`isPrimaryKey`、`isForeignKey`、`isSequence`、`isConstant`、`isMapped`）。
  - `modelRows[]`：來自 `DraftJson`（模型原始輸出）的逐格資料，含 `value`、`normalizedValue`、`status`、`origin`、`evidence[]`、`issues[]`。
  - `finalRows[]`：來自 `VerifiedExtractionJson` / `FinalJson`（人工覆核或最終核准版本）的逐格資料，並自動計算 `changedFromModel` 與 `modelValue` 差異對照。
  - `projectedDbRows[]`：直接從本機 SQLite 業務表透過 `projection_links` 查出的實際寫入資料列。
- `taskExecutions[]`：最近 20 筆模型執行紀錄（含耗時與 Token 數）。
- `representation`：當 `includeRepresentation=true` 時附帶原始文件結構（Email / DOCX / PDF 區塊），供前端點擊證據即時高亮。

### 3.3 `POST /api/extraction-results/{docId}/dry-run`
- Request Body：`{ "modelProfileOverride": "dg-request-v1-lora-qwen3b-v3" }`
- 透過既有 `ITaskRuntime` 執行無狀態 `dryRun = true` 模型推論（不異動資料庫原文件狀態），並將模型即時輸出直接映射回 `tables[]` 結構回傳，供前端即時比較不同微調模型（如 `Phi-4-mini v3`、`Qwen2.5-3B v3`、`llama3.1`）的實際擷取效果。

---

## 4. 前端介面功能導覽（`#/results`）

### 4.1 五種資料視角分頁與進階篩選（V2.6 升級）
1. **`⚖ Model Compare`（多模型並排比較）**：讀取本機 SQLite `model_extraction_runs` 持久化紀錄，支援自訂勾選欲比較之模型（例如 `Phi-4-mini v6 Q8_0` vs `v5 Q8_0` vs `v4 Q8_0` vs `v3 Q8_0` vs `Qwen2.5-3B v3` vs `llama3.1`）、指定 Baseline 模型、開啟 `Only Diffs` 只看差異欄位，並自動顯示逐模型得分與明確的模型來源／GT 匯入標章。
2. **Model Draft**：呈現模型原始擷取結果（依 SQL 欄位名與業務標籤對照顯示），並標記欄位狀態（`PRESENT` / `NOT_FOUND` / `AMBIGUOUS`）與確定性驗證異常。
3. **Verified / Final**：呈現覆核核准後的最終結果，所有與模型原始輸出不同的欄位會以琥珀色高亮並顯示 `Model was: ...` 差異提示。
4. **Projected DB (SQLite)**：直接呈現本機 SQLite 業務資料表中已落地的真實列（含自動遞增 `REQUEST_KEY_NO`、`REQUEST_CARR_SEQ`、`REQUEST_FLAG`、`REQUEST_IN_USER`、`REQUEST_IN_DATE`）。
5. **⚡ Live Dry-Run**：透過上方 **Live Model Trial** 下拉選單挑選任一已註冊模型並點擊 `▶ Run Model (Dry-Run)`，即時檢視該模型於本機 PC 推論出的 Table 結果、耗時與 Token 數，並留存 Dry-Run 歷史紀錄。

- **左側文件清單進階篩選器**：支援依 **Schema**、**Template 版型（`templateGroup`）**、**狀態**、**單一模型 Profile**、**必備多模型交集（Required Models）**、**僅顯示多模型案件（Multi-Model Only）** 與關鍵字即時篩選。

### 4.2 表格與欄位控制工具列
- **All DDL Cols**：預設僅顯示有對應（`isMapped`）的欄位與主外鍵／常數欄；勾選後可顯示 DDL 內所有未對應空欄位（例如 `REQUEST_UP_USER`、`REQUEST_OFFICE_ID`）。
- **Hide Empty**：自動隱藏全列為空的可選欄位（對擁有 37 欄的 `POWER_AUTOMATE_DGREQUEST_GOODS` 極為實用）。
- **DDL Columns ▾**：每張 Table 皆可展開查看完整 SQL 欄位字典。
- **Card View / Table Grid**：子表支援「橫向 SQL 表格」與「直向欄位卡片」一鍵切換。
- **Evidence & View Source**：點擊任一儲存格的證據標籤（例如 `email_p5`）會自動開啟右側原始文件預覽並捲動高亮對應區塊。
- **CSV / JSON 匯出**：將目前檢視模式下的 Table 欄位結果匯出為 CSV 檔或複製為以 SQL 欄位名為 Key 的 JSON。

---

## 5. 操作指南：本機後端啟動與 GitHub Pages 連線

### 步驟 1：在本機 PC 啟動 C# Backend API
```powershell
cd "d:\Document Extraction\backend\src\DocExtraction.Api"
dotnet run --urls "http://127.0.0.1:5106"
```
確認健康檢查正常：`http://127.0.0.1:5106/api/health`。
- `appsettings.json` 已預設允許 CORS 來源 `https://brucechen14.github.io`，且 `Program.cs` 已內建 `Access-Control-Allow-Private-Network: true` Middleware。

### 步驟 2：開啟 GitHub Pages 前端並連線本機 PC
開啟瀏覽器前往：
- **`https://brucechen14.github.io/Document-Extraction/`**

依使用情境選擇連線方式：
- **情境 A（就在同一台 PC 上用 Chrome / Edge 瀏覽）**：
  - 網頁預設自動連線 `http://127.0.0.1:5106/api`，只要步驟 1 已啟動即可直接看到 `● API Healthy` 與所有本機模型擷取資料。
- **情境 B（從其他電腦／手機瀏覽，或使用 HTTPS Tunnel）**：
  1. 在本機 PC 開啟另一個終端機執行 Tunnel（二選一）：
     ```powershell
     # 方式 1：ngrok（本機已安裝）
     ngrok http 5106

     # 方式 2：Cloudflare Quick Tunnel
     cloudflared tunnel --url http://127.0.0.1:5106
     ```
  2. 複製產生的 `https://xxxx.ngrok-free.app`（或 `https://xxxx.trycloudflare.com`）網址。
  3. 點擊前端右上角 **`● API Offline ⚙`** 按鈕 → 貼上網址 → 按 **Save & Test**（前端會自動儲存於瀏覽器 `localStorage`，並於遠端請求自動夾帶 `ngrok-skip-browser-warning: true`）。
  4. 亦可點擊 **Share Link** 產生帶 `?api=...` 參數的一鍵連線網址。

### 步驟 3：若日後修改前端，如何重新發佈到 GitHub Pages
在專案根目錄執行：
```powershell
.\scripts\publish-gh-pages.ps1
```
腳本會自動執行 `npm run build:gh-pages`（加上 `--base-href /Document-Extraction/` 與 `404.html` / `.nojekyll`），並將建置結果推送至 `gh-pages` 分支更新 GitHub Pages 站點。
