# 專案現況盤點與技術相容性分析報告 (PROJECT_DISCOVERY.md)

> **專案名稱：** 異質文件資料擷取系統 V1 (Document Extraction V1)  
> **評估日期：** 2026-11-18  
> **執行階段：** Phase 0 — Repo Discovery & Implementation Plan  
> **依據規範：** `docs/specs/Document_Extraction_V1_Implementation_Spec.md`

---

## 1. 專案儲存庫 (Repo) 現況盤點

### 1.1 資料夾與檔案現況
- **專案根目錄：** `D:\Document Extraction`
- **現有內容：**
  - `doc/Document_Extraction_V1_Implementation_Spec.md`（完整技術規格書）
  - 尚未初始化 Git 儲存庫（無 `.git`）。
  - 目前為全新起始專案（Greenfield Repository），尚未有任何既存程式碼、遺留設定或雜亂套件干擾。
- **沿用與重複建立評估：**
  - 因無既有專案程式碼，不需進行程式碼遷移或相容舊版資料庫。
  - 資料夾結構可 100% 嚴格遵照規格書 1.3 節推薦之架構建立，確保分層純淨度（Clean Architecture）。

### 1.2 本機基礎開發工具鏈盤點
經由命令列探測確認本機已具備之開發工具與版本：

| 工具 / Runtime | 版本 | 本機路徑 / 說明 | 評估建議 |
|---|---|---|---|
| **.NET SDK** | **6.0.401** | `C:\Program Files\dotnet\sdk\6.0.401` | 專案統一鎖定目標架構 `net6.0`，後續 C# 專案均以此編譯與測試，不強求安裝 .NET 8。 |
| **Node.js** | **v24.20.0** | `C:\Program Files\nodejs\node.exe` | 支援現代前端建置標準。 |
| **npm** | **11.19.0** | 全域 npm | 套件管理工具。 |
| **Angular CLI** | **21.1.4** | 全域安裝 | 可直接透過 `ng new frontend` 建立 Angular 21 專案。 |
| **SQLite** | 3.x (Runtime 內建) | 透過 `Microsoft.EntityFrameworkCore.Sqlite` 6.0.x 管理 | 符合規格書本機輕量化持久化要求。 |

---

## 2. 本機 AI / OCR 環境實測盤點

針對規格書第 0.3 節、第 6.1.1 節要求：「優先重用本機已安裝模型與套件，不要重複下載或安裝」，實測盤點結果如下：

### 2.1 Ollama LLM 服務
- **服務狀態：** 本機 `http://localhost:11434` 正常運行，版本為 **0.17.7**。
- **本機已安裝模型清單：**
  1. `llama3.1:latest`（8.0B，Q4_K_M，檔案大小 4.9 GB，digest `46e0c10c039e`）
  2. `qwen2.5-coder:7b`（7.6B，Q4_K_M，檔案大小 4.7 GB，digest `dae161e27b0e`）
- **Ollama API 呼叫實測：**
  - 分別對 `llama3.1:latest` 與 `qwen2.5-coder:7b` 發送 `POST /api/chat`（設定 `format: "json"`、`stream: false`、`temperature: 0`）。
  - 兩者均順利通過結構化 JSON 輸出驗證，回傳有效 JSON。
- **相容性重點調整：**
  - 規格書提及之模型標籤為 `llama3`，本機實際安裝完整 Tag 為 `llama3.1:latest`。
  - **重要決策：** 在配置與 Provider 實作中應明確指定 `llama3.1:latest`，絕不可傳入 `llama3`，以免 Ollama 因名稱不吻合向外網重新拉取數 GB 的模型。

### 2.2 Python、PaddlePaddle 與 PaddleOCR
- **Python 環境衝突排查：**
  - 本機預設 Python 3.11 (`C:\Users\chen0205\AppData\Local\Programs\Python\Python311\python.exe`) 在載入 `paddleocr` 時回報 `[WinError 127] torch/lib/shm.dll` 動態函式庫衝突。
  - 本機 Anaconda 獨立虛擬環境 **`C:\Users\chen0205\anaconda3\envs\ocr_312\python.exe` (Python 3.12.12)** 已完整安裝且相容所有必要套件：
    - `paddlepaddle: 3.0.0`
    - `paddleocr: 3.3.2`
    - `PyMuPDF (fitz): 1.26.7`
    - `pydantic: 2.12.5`
- **已安裝快取模型實測：**
  - 模型儲存於本機目錄：`C:\Users\chen0205\.paddlex\official_models`。
  - 涵蓋完整檢測與識別模型：
    - `PP-LCNet_x1_0_doc_ori`
    - `PP-LCNet_x1_0_textline_ori`
    - `PP-OCRv5_server_det`
    - `PP-OCRv5_server_rec`
    - `en_PP-OCRv5_mobile_rec`
    - `PP-OCRv4_mobile_det`
    - `PP-OCRv4_mobile_rec`
    - `en_PP-OCRv4_mobile_rec`
    - `UVDoc`
  - 執行端到端 OCR 圖像辨識實測，確認直接載入本機快取（`Model files already exist. Using cached files.`），完全無聯網下載行為。
- **PaddleOCR 3.3.2 (PaddleX v3) API 呼叫特性：**
  - 初始化：接受 `text_detection_model_name`、`text_recognition_model_name`。
  - 預測方法：在 3.3.2 應優先調用 `.predict()`（避免調用 `.ocr()` 產生 DeprecationWarning）。
  - 回傳結果格式：由舊版 2.x 的巢狀清單改為包含 `rec_texts`、`rec_scores`、`rec_boxes`、`dt_polys` 的字典結構。
  - 效能與離線設定：執行時必須注入環境變數 `DISABLE_MODEL_SOURCE_CHECK=True`，避免初始化時耗時檢查官方遠端主機。

---

## 3. 規格與現有環境的相容性分析

### 3.1 可以直接實作的部分
1. **乾淨分層架構 (Clean Architecture)**：
   - C# Web API / Orchestrator、Python Document Parser CLI、Angular Review UI、SQLite 三層職責清晰，可完全依規格落地。
2. **SQLite 資料庫與 Outbox 機制**：
   - 規格定義的 5 張核心資料表 (`documents`, `canonical_samples`, `document_events`, `review_audit`, `outbox_messages`) 語法標準，搭配 C# EF Core / Dapper 即可直接使用，無須改動欄位結構。
3. **Evidence-based Extraction 核心契約**：
   - `rawValue`、`status` (`PRESENT | NOT_FOUND | UNREADABLE | AMBIGUOUS`)、`evidence: [{blockId, quote}]` 之輸出契約完整，與 Ollama JSON Schema 拘束相容。
4. **C# 確定性驗證閘門 (Validation Gate)**：
   - JSON 語法、狀態一致性、Evidence ID / Quote / Value 對應、Container ISO 6346 Checksum、重量單位轉換與主檔代碼映射，皆可純以 C# 程式庫在後端確定性運算完成。
5. **PDF 座標標準化**：
   - PyMuPDF 結合正規化座標 `[x0, y0, x1, y1]` (NORMALIZED_TOP_LEFT)，與 Angular PDF.js 之 Viewport 映射完全相容。

### 3.2 必須配合目前專案環境調整之處

| 規格項目 | 規格書建議 | 現有環境實際狀況 | 調整處置方案 |
|---|---|---|---|
| **.NET SDK 版本** | 規格書未強制限定版本（通常為 .NET 8） | 本機安裝為 **.NET 6.0.401** | **統一使用 `net6.0` TargetFramework**。使用 EF Core 6.0、ASP.NET Core 6.0 相關官方套件，確保建置與測試無需額外安裝 SDK。 |
| **Ollama 模型名稱** | 規格書寫 `llama3` | 本機安裝為 **`llama3.1:latest`** | C# 配置與推論呼叫端統一指定為 **`llama3.1:latest`**，並支援以 `qwen2.5-coder:7b` 作為對照模型。 |
| **Python 直譯器** | 規格書寫 `python` | 系統預設 Python 3.11 存在 DLL 衝突，Conda `ocr_312` 完整相容 | C# 配置檔中的 `PythonExecutable` 預設指定為：`C:\Users\chen0205\anaconda3\envs\ocr_312\python.exe`，並支援環境變數覆寫。 |
| **PaddleOCR API 版本** | 規格書提及傳統 PP-Structure / PaddleOCR | 本機安裝為最新版 **PaddleOCR 3.3.2 (PaddleX 架構)** | Parser 呼叫應使用 3.3.2 之 `.predict()` 介面，依其回傳的 `rec_texts`、`rec_boxes` 解析，避免複製舊版 2.x 的 `ocr()` 巢狀清單解析程式碼。 |
| **PaddleOCR 連線檢查** | 預設聯網連線檢查 | 本機執行需要快速無阻礙離線啟動 | 在執行 Parser 時注入 `DISABLE_MODEL_SOURCE_CHECK=True`。 |

### 3.3 技術限制與潛在風險

1. **Windows 檔案路徑與長度限制 (MAX_PATH)**：
   - 原始文件儲存路徑如 `./data/raw/SHA256/...` 需注意 Windows 路徑分隔符與字元編碼，建議所有 C# 與 Python 內部均統一使用 `Path.Combine` 與正斜線處理。
2. **SQLite 檔案併發寫入鎖定 (Concurrency Lock)**：
   - 規格書明確指示：SQLite 寫入者僅限 C# API/Host，Python Parser 只輸出 JSON 檔案，不直連 SQLite。此架構能有效規避鎖定競爭。
   - 另外開啟 WAL 模式，所有交易保持短小，禁止在交易內部呼叫 Ollama 或 Python Parser。
3. **模型 Context Window 與長文件**：
   - `llama3.1:latest` context 為 128k，`qwen2.5-coder:7b` 為 32k。雖然單次容納量大，但規格明確要求：若超過設定之安全輸入長度，必須標記 `DOCUMENT_TOO_LONG` 並送人工覆核，嚴格禁止靜默截斷。
4. **PDF.js 與 Angular 21 整合**：
   - Angular 21 為較新版本，引入 `pdfjs-dist` 時需注意 Worker 載入路徑與 SSR/Hydration 設定（建議 Review UI 採純 Client-side 模式渲染）。

---

## 4. 模組現況對照表

| 模組 | 規格書要求 | 目前狀態 | 預計處置 |
|---|---|---|---|
| **C# Backend (API / Domain / Infra)** | ASP.NET Core 6.0 Web API、EF Core SQLite、狀態機、檔案儲存 | 尚未建立 | 於 Phase 1 建立基礎骨架 |
| **SQLite Migration** | 5 張核心資料表與索引 | 尚未建立 | 於 Phase 1 建立 Migration 與 Initializer |
| **Python Document Parser** | PyMuPDF + PaddleOCR 3.3.2 + EML MIME 解析 | 尚未建立 | 於 Phase 2 建立 CLI 工具（指向 `ocr_312`） |
| **DocumentRepresentation JSON** | 統一規格 JSON 輸出（保留 Block ID、座標、結構） | 規格定義完備 | 於 Phase 2 實作輸出與 Pydantic 契約 |
| **DerivedText & Few-shot Assembly** | 依閱讀順序排版、Block ID 標籤、Namespace 隔離 | 尚未建立 | 於 Phase 3 實作於 C# Application Layer |
| **LLM Provider** | Ollama HTTP API 整合，輸出結構化 Draft JSON | 尚未建立 | 於 Phase 3 實作 `OllamaExtractionProvider` |
| **Deterministic Validator Gate** | 5 層檢核（JSON、Status、Evidence、Required、業務規則） | 尚未建立 | 於 Phase 4 實作純 C# Domain/Validation |
| **Review UI** | Angular 21 雙欄介面（PDF.js + 座標 Overlay + 動態表單） | 尚未建立 | 於 Phase 5 建立 Angular 專案 |
| **Minimal Outbox / Output** | 單一序列化 Dispatcher BackgroundService + File Adapter | 尚未建立 | 於 Phase 6 實作 |
| **Metrics & Baseline** | 抽樣稽核、Exact Match、各欄位精準度指標 | 尚未建立 | 於 Phase 7 實作 |

---

## 5. 待使用者／業務決策事項摘要 (OPEN QUESTIONS)

以下關鍵業務問題在進入後續相關階段前需持續釐清（已整合至開發計畫）：
1. **`SI_V1` 完整欄位定義**：哪些欄位在 V1 屬於 Blocking Required？（例如 Consignee、NotifyParty、TotalGrossWeight 是否允許為 `NOT_FOUND`）。
2. **港口代碼與櫃型代碼主檔來源**：初始是否提供簡易內建 Master Data（如 `ports.json`、`container_types.json`）供 UN/LOCODE 與 ISO Type 映射？
3. **下游輸出形式**：V1 初始是否以輸出至檔案系統目錄（`FileOutputAdapter`）作為閉環完成驗收？
