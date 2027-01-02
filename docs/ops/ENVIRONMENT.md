# 本機開發環境盤點報告 (ENVIRONMENT.md)

> 記錄時間：2026-11-18  
> 目的：記錄本機已安裝之 .NET、Angular、Python、PaddleOCR 與 Ollama LLM 環境版本，供 V1 實作階段配置與引用，避免重複安裝或重新下載模型。

---

## 1. 執行作業系統與基礎工具

| 項目 | 本機規格 / 版本 | 備註 |
|---|---|---|
| 作業系統 | Windows 10/11 (win32 x64) | PowerShell 終端機 |
| **.NET SDK** | **8.0.428** (`C:\Users\chen0205\AppData\Local\Microsoft\dotnet\sdk\8.0.428`) | 後續 C# 專案統一以 **`net8.0` (LTS)** 為目標架構 |
| Node.js | **v24.20.0** | 支援 Angular 21 |
| npm | **11.19.0** | |
| Angular CLI | **21.1.4** | 用於前端 Review UI 開發 |
| 資料庫 | **SQLite 3** | 透過 C# EF Core / Microsoft.Data.Sqlite 存取 |

---

## 2. Ollama LLM 服務與本機模型

Ollama 服務正常運行於本機預設連接埠 `http://localhost:11434`。

| 項目 | 現況細節 | 驗證結果 |
|---|---|---|
| Ollama 版本 | **0.17.7** | 正常運行 |
| API 端點 | `POST http://localhost:11434/api/chat` | 支援 `stream: false` 與 `format: "json"` |
| 模型 1 | **`llama3.1:latest`** (8.0B, Q4_K_M, 4.9 GB, digest `46e0c10c039e`) | **已實測通過**：可成功回傳合法結構化 JSON |
| 模型 2 | **`qwen2.5-coder:7b`** (7.6B, Q4_K_M, 4.7 GB, digest `dae161e27b0e`) | **已實測通過**：可成功回傳合法結構化 JSON |

> **重要注意事項：**
> 規格書中提及之 `llama3`，本機實際安裝的 Tag 為 `llama3.1:latest`。
> 在 C# `appsettings.json` 與推論配置中，**務必使用 `llama3.1:latest`**，避免因名稱不完全相符觸發 Ollama 嘗試重新向網路拉取模型。

---

## 3. Python、PaddlePaddle 與 PaddleOCR 環境

本機存在多組 Python 環境，經過詳細比對與實測，確認專案專用 Python 應指向 Conda 環境 `ocr_312`。

### 3.1 Python 環境比對

| 環境路徑 | Python 版本 | 狀態與相容性 |
|---|---|---|
| `C:\Users\chen0205\AppData\Local\Programs\Python\Python311\python.exe` | 3.11.9 | 存在 `torch/lib/shm.dll` 依賴衝突，無法載入 paddleocr |
| `C:\Users\chen0205\anaconda3\python.exe` | 3.9.7 | 未安裝 paddle / paddleocr |
| **`C:\Users\chen0205\anaconda3\envs\ocr_312\python.exe`** | **3.12.12** | **完整可用，已安裝所有必要套件且已驗證通過** |

### 3.2 `ocr_312` 套件清單

- **Python**：3.12.12
- **PaddlePaddle**：3.0.0
- **PaddleOCR**：3.3.2 (基於 PaddleX v3 新架構)
- **PyMuPDF (fitz)**：1.26.7
- **Pydantic**：2.12.5

### 3.3 本機已快取之 PaddleOCR / PaddleX 模型目錄

模型儲存於目錄：`C:\Users\chen0205\.paddlex\official_models`  
包含模型：
1. `PP-LCNet_x1_0_doc_ori`（文檔方向分類）
2. `PP-LCNet_x1_0_textline_ori`（文本行方向分類）
3. `PP-OCRv5_server_det`（文字偵測服務端模型）
4. `PP-OCRv5_server_rec`（文字識別服務端模型）
5. `en_PP-OCRv5_mobile_rec`（英文文字識別輕量模型）
6. `PP-OCRv4_mobile_det`（v4 文字偵測模型）
7. `PP-OCRv4_mobile_rec`（v4 文字識別模型）
8. `en_PP-OCRv4_mobile_rec`（v4 英文識別模型）
9. `UVDoc`（文檔形變校正）

### 3.4 PaddleOCR 3.3.2 呼叫注意事項

1. **環境變數設置**：
   執行時需注入 `DISABLE_MODEL_SOURCE_CHECK=True`，避免初始化時對官方來源進行網路連通測試造成延遲或離線超時。
2. **API 介面相容性**：
   PaddleOCR 3.3.2 初始化採用 PaddleX 架構，支援傳入 `text_detection_model_name`、`text_recognition_model_name`，調用預測應使用 `.predict()`（`.ocr()` 仍相容但有 DeprecationWarning）。
3. **回傳資料格式**：
   輸出格式為包含 `rec_texts`、`rec_scores`、`rec_boxes`、`dt_polys` 的字典結構，解析器需以此格式提取正規化 bbox 與辨識文字。
4. **實測結果**：
   已使用合成文字圖片執行端到端 OCR 辨識，辨識率達 0.9788，確認無需聯網下載任何權重。

---

## 4. 系統建議配置預設值

```json
{
  "Parser": {
    "PythonExecutable": "C:\\Users\\chen0205\\anaconda3\\envs\\ocr_312\\python.exe",
    "EntryPoint": "./parser/parse_document.py",
    "EnvironmentVariables": {
      "DISABLE_MODEL_SOURCE_CHECK": "True"
    },
    "DefaultDpi": 300,
    "EnableOcrFallback": true
  },
  "LLM": {
    "Provider": "Ollama",
    "BaseUrl": "http://localhost:11434",
    "DefaultModel": "llama3.1:latest",
    "CandidateModels": [
      "llama3.1:latest",
      "qwen2.5-coder:7b"
    ],
    "Temperature": 0,
    "TimeoutSeconds": 120,
    "UseJsonSchemaFormat": true,
    "Stream": false
  }
}
```
