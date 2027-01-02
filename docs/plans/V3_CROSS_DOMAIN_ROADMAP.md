# V3 未來方向與架構藍圖：跨領域快速導入、純 OCR＋小模型泛化與極簡部署（V3_CROSS_DOMAIN_ROADMAP.md）

> **文件狀態：** Draft / Research Roadmap（分支 `v3`，基於 V2-6 `v6` 里程碑 `423d68a` 延伸）  
> **建立日期：** 2027-01-02  
> **核心動機：** V1～V2 已在船公司場景（`SI_V1`、`OOG_V1`、`DG_BOOKING_V1`、`DG_REQUEST_V1`）驗證「全地端、可追溯證據、確定性裁決、單卡 8 GB QLoRA 特化（`Phi-4-mini v6 Q8_0` 96.7% F1 / 11.9s）」的完整閉環。V3 的目標是將這套架構**去航運化並極簡化**，讓其他垂直產業（例如**工程驗收：設計／驗收表單 vs. 案場手寫白板照片比對**）也能在不重寫核心、不依賴 VLM、不需數月標註的前提下快速導入（Fast Adoption）。

---

## 0. 不可妥協的核心架構原則（Non-VLM Mandate）

V3 **堅持不走端到端 VLM（Vision-Language Model）黑盒路線**，延續並強化 V1–V2 最具護城河的四層分離架構：

```text
任意來源（PDF / Email / DOCX / Excel / 案場白板照片）
   │
   ▼  [Layer 1: 確定性前處理 + 輕量 ONNX OCR / Parser]
DocumentRepresentation JSON（固定 Block ID + 精準 BBox + 行列結構）
   │
   ▼  [Layer 2: 單一共用 3B–4B 純文字小模型 (Universal Protocol SLM) + 選配輕量 LoRA Adapter]
Compact sparse_ref JSON（rawValue + blockId）
   │
   ▼  [Layer 3: C# SparseExtractionHydrator + Deterministic Validator / Reconciler]
證據回填 + 確定性規則檢核 / 跨文件差異與容差比對（±5mm、單位換算、漏項攔截）
   │
   ▼  [Layer 4: Angular Review & Reconcile Console + 資料飛輪]
左右並排 BBox 高亮覆核 → 核准寫表／簽核報告 → 免費累積微調資料
```

### 為什麼堅持純 OCR + 純文字小模型（Text SLM）而不走 VLM？
1. **精準且可歸責的空間定位**：BBox 由偵測模型確定性產出，絕無 VLM 座標幻覺；發生錯誤時能立即拆清是「OCR 認字錯」還是「LLM 語意對應錯」。
2. **硬體與部署門檻極低**：3B～4B 純文字模型（`Phi-4-mini` / `Qwen2.5-3B`）僅需 ~3–4.7 GB RAM/VRAM，普通辦公電腦或低階顯卡即可離線運作；微調成本低，容易在中小企業與現場端落地。
3. **跨模態統一管線**：無論 PDF、`.msg`、`.docx` 或現場照片，全部收斂為同一份 `DocumentRepresentation`，所有抽取、驗證、比對與覆核介面 100% 共用。

---

## 1. 四大核心演進支柱（V3 Pillars）

### 支柱一：無 VLM 吃下「案場手寫白板照片」＋ 拔除重型 PaddlePaddle 依賴

工程驗收場景（如自主檢查牌／現場白板手寫拍照）的痛點在於**斜拍透視變形、反光、繁中手寫與工程符號（`Φ16@150`、`GL-3.5m`、`C280`）**，同時部署時 `PaddlePaddle + CUDA` 是最沉重的環境門檻。

1. **確定性影像前處理（OpenCV 輕量管線）**
   - 白板四邊輪廓偵測與透視矯正（Perspective Warp / Deskew），將斜拍白板拉正為平面。
   - 光照均勻化／去反光與自適應對比增強，降低馬克筆反光對偵測框的干擾。
2. **OCR 升級為 `PP-OCRv5` ONNX（`RapidOCR` / `OnnxOCR` / `Microsoft.ML.OnnxRuntime`）**
   - **PP-OCRv5** 仍維持標準兩階段 `DBNet`（文字偵測）+ `SVTR`（文字辨識）架構（非 VLM），但針對**繁簡中文手寫、中英數混排與複雜場景文字**大幅強化，同時保留精準 BBox 座標輸出。
   - 將 `PP-OCRv5` 匯出為 **ONNX** 並以 **ONNX Runtime（CPU / OpenVINO）** 執行：
     - 徹底移除沉重的 `PaddlePaddle` 框架與 CUDA 版本衝突問題。
     - 針對白板細字調整 `det_limit_side_len`（`736～960`）以兼顧手寫小字召回率與 CPU 速度。
     - 未來甚至評估直接在 C# 以 `Microsoft.ML.OnnxRuntime` 呼叫，進一步朝「生產環境零 Python 依賴」演進。

---

### 支柱二：跨領域快速導入——「通用協議底座（Universal Protocol SLM）」＋ 三階段冷啟動

借鏡 **[NuExtract](https://huggingface.co/numind)**（Phi / Qwen 純文字小模型做通用 Schema-Following 結構化抽取）的設計哲學，V3 不為每個新產業從頭訓練獨立整包模型，而是拆分為**「一次通用預適配」＋「新領域極速冷啟動」**：

#### A. 一次性的跨領域「通用抽取底座」（Protocol-Level Pre-adaptation）
將 V2 訓練學到的兩件事解耦——把「**讀懂 `DocumentRepresentation` ＋ 嚴格遵守 `sparse_ref` 證據協議 ＋ 依動態輸入 Schema 抽取**」單獨訓練成一顆**跨領域通用底座**（`Phi-4-mini` 3.8B 或 `Qwen2.5-3B`）：
- **Schema-in-Context 訓練**：將目標欄位定義（精簡版 Schema Template）動態放入 Prompt，混入航運（`SI` / `DG` / `OOG`）與跨產業表單（發票、工地自主檢查表、檢驗報告）資料，教模型「無論給予何種 Schema，都只抽取原文存在之欄位並回傳 `blockId`，缺漏即省略」。
- **OCR 雜訊抗性訓練（OCR-Noise Augmentation）**：在訓練樣本的 `DocumentRepresentation` 中刻意注入模擬手寫 OCR 雜訊（如 `0/O`、`1/I/l`、`Φ/Ø` 混淆、斷行破碎、座標微擾、簡繁混雜），讓純文字小模型天生具備從髒 OCR 文字還原結構化欄位的容錯能力。

#### B. 新領域三階段極速冷啟動（Day 1 即可上線）

| 階段 | 導入時程 | 做法 | 預期效果 |
|---|---|---|---|
| **Stage 1：零訓練冷啟動** | **Day 1（< 1 小時）** | 1. 上傳空白 Excel 檢查表／PDF 表單（或 SQL DDL）自動產生 `spec.json` 與比對規則。<br/>2. 提供 3～5 筆 `canonical_samples`（Few-shot）。<br/>3. 直接跑**通用抽取底座** + Ollama / `llama.cpp` **GBNF / JSON Schema Constrained Decoding**。 | 零微調即可進 Review UI 運作，杜絕 JSON 格式破掉。 |
| **Stage 2：合成資料暖啟動（選配）** | **第 1 天～第 1 週** | 針對工地簡寫（`RC`、`配筋`、`#4@15`、`柱C1`）建立 20 筆術語對照表 → 程式批量合成 200 筆「含模擬 OCR 雜訊的 `DocumentRepresentation` + 正確 JSON」→ 在共用底座上訓練 **5～10 分鐘輕量 LoRA Adapter（20–50 MB）**。 | 無需苦等真實標註累積，即可快速吃下專有術語與簡寫。 |
| **Stage 3：HITL 飛輪迭代** | **上線後持續** | 現場人員於 Review / Reconcile UI 修正錯誤並簽核 → 自動累積 `VerifiedExtractionJson` → 定期更新該領域 20–50 MB 專屬 Adapter（以 Ollama `ADAPTER` 或 `llama.cpp --lora` 熱掛載於**同一顆共用底座**）。 | 越用越準，且多產業共用同一份底座權重，不膨脹磁碟與顯存。 |

---

### 支柱三：架構抽象為「Domain Pack」＋ 跨來源確定性比對引擎（`*.reconcile`）

#### 1. 去航運化：`Core Engine` ＋ 可插拔 `Domain Pack`
將目前 `shipping.*` 命名與設定抽象為通用核心，任何產業只需交付一個標準資料夾（或 ZIP 包）：

```text
domain_packs/
├── shipping_dg_request_v1/        # 船公司危險品申請（已落地 v6）
│   ├── spec.json                  # 欄位與 DB Table 映射
│   ├── rules.json                 # 宣告式規則（UN Code / 必填 / 範圍）
│   ├── canonical_samples.json     # 3–5 筆冷啟動範例
│   └── adapter.gguf (optional)    # 領域專屬輕量 LoRA
│
├── shipping_si_vs_bl_v1/          # 船公司跨文件核對（SI vs. Draft B/L）
│   ├── spec.json
│   └── reconcile_rules.json
│
└── construction_whiteboard_v1/    # 工程驗收（設計表單 vs. 案場白板拍照）
    ├── spec.json                  # 共同驗收欄位（構件編號、尺寸、配筋、日期、檢查人員）
    ├── reconcile_rules.json       # 容差與比對規則（如：構件編號=EXACT、尺寸=TOLERANCE ±5mm）
    ├── canonical_samples.json     # 3–5 張真實白板照＋標註
    └── adapter.gguf (optional)
```

#### 2. 通用跨來源比對任務（`document.reconcile`）
- **絕不讓 LLM 直接回答「兩份資料有沒有一樣」**，嚴格維持**理解與裁決分離**：
  1. 來源 A（驗收表單 PDF/Excel 或 SI）與來源 B（現場白板照片或 Draft B/L）各自獨立走 `Parse → Extract`，產出對齊相同 Schema 的 JSON（皆附 `blockId` + BBox）。
  2. **C# `DeterministicReconciler`** 依據 `reconcile_rules.json` 執行逐欄比對：
     - `EXACT`（精確一致，如構件編號、UN Number、貨櫃號）
     - `NUMERIC_TOLERANCE`（數值容許誤差，如 `±5mm`、`±2%`，含 `cm ↔ mm` / `kg ↔ mt` 單位自動換算）
     - `DATE_NORMALIZED`（跨格式日期正規化比對，含民國年 `115/12/30` ↔ 西元年 `2026-12-30`）
     - `PRESENCE_REQUIRED`（任一方缺漏立即標紅）
  3. **Angular 並排核對介面（Dual-Source Reconcile Console）**：左窗顯示來源 A（表單高亮）、右窗顯示來源 B（白板照片 BBox 高亮）、中間列出紅／黃／綠差異清單，讓現場工程師或航運 OP 30 秒內聚焦紅燈項目完成簽核。

#### 3. 擴充 Schema 匯入入口（Excel / 空白表單 Onboarding）
在 V2 已有的 `POST /api/schemas/draft-from-ddl` 之外，新增 **Excel 自主檢查表／CSV 欄位清單匯入器**，讓不懂 SQL DDL 的非 IT 產業（營造、製造、品保）也能在介面勾選欄位與容差規則即產出 `spec.json` 與 `reconcile_rules.json`。

---

### 支柱四：10 分鐘極簡部署（從開發者環境收斂為一鍵交付）

| 元件 | V2 現況（4 套獨立執行環境） | V3 極簡部署目標 | 效益 |
|---|---|---|---|
| **前端 UI** | Node.js + Angular Dev Server（或 GitHub Pages） | Angular `build` 靜態檔直接內嵌於 C# ASP.NET Core `wwwroot` | **終端免裝 Node.js**，開單一 Port 即可使用 |
| **OCR / Parser** | Python 3.12 + PaddlePaddle 3.0 + PaddleOCR | **ONNX Runtime + `PP-OCRv5` ONNX**（極小 CPU Container，或 C# `Microsoft.ML.OnnxRuntime` 原生整合） | **徹底消除 PaddlePaddle / CUDA 環境安裝痛點**，普通筆電 CPU 可跑 |
| **模型推論** | Ollama（各版本獨立整包 4.7 GB 模型） | Ollama / `llama.cpp`：**1 顆共用 3B–4B 底座 GGUF + 各領域數十 MB `Domain Pack`（含選配 LoRA）** | 裝一次底座，匯入新產業只需匯入一個 ZIP |
| **整體交付** | 多視窗手動啟動 | **單一 `docker compose up`** 或 **Windows 一鍵離線安裝包**（C# 單檔 + SQLite + ONNX OCR + Ollama） | 非開發團隊 10 分鐘完成地端離線部署 |

---

## 2. 分階段驗證與實作路線（V3-0 ～ V3-4）

在投入任何重構之前，先以 **Phase V3-0（低成本可行性驗證）** 確認純 OCR 與通用底座的實戰天花板：

| 階段 | 主題 | 關鍵交付與驗收目標 |
|---|---|---|
| **V3-0（PoC 驗證）** | 白板純 OCR 上限 + 通用底座 Zero-shot 測試 | 1. 收集 5～10 組真實「工程驗收表單＋案場手寫白板照」，實測 **OpenCV 矯正 + `PP-OCRv5` (ONNX)** 的繁中手寫辨識率（CER）與 BBox 切塊準度。<br/>2. 以現有 `Phi-4-mini` 驗證「Schema 放進 Prompt（類 NuExtract）」在未見 Schema 上的 Zero-shot F1 基準。 |
| **V3-1** | OCR 輕量化與白板前處理管線 | `parser/` 新增 `image_preprocess.py`（OpenCV 透視矯正／去反光）與 `onnx_ocr_adapter.py`（`PP-OCRv5` ONNX / RapidOCR），維持 `DocumentRepresentation` 100% 向下相容。 |
| **V3-2** | 通用 `Domain Pack` 與 `document.reconcile` 引擎 | 抽象 `Domain Pack` 載入器、實作 Excel/表單匯入產生 `spec.json`、新增 C# `DeterministicReconciler`（含容差與民國年正規化）與 Angular 雙來源並排 BBox 核對介面（同時驗證「工程白板比對」與「航運 SI vs. B/L」）。 |
| **V3-3** | Universal Protocol SLM ＋ OCR 雜訊預適配 ＋ Multi-LoRA | 訓練一顆跨領域 `sparse_ref` 通用小模型底座（含 OCR-Noise Augmentation），整合 Ollama / `llama.cpp` GBNF Constrained Decoding 與輕量 Domain LoRA Adapter 切換。 |
| **V3-4** | 一鍵離線部署封裝 | Angular 內嵌進 C# `wwwroot`、產出單一 `docker-compose.yml` 與 Windows 離線交付包，達成普通 PC 10 分鐘內完成安裝與新領域匯入。 |

---

## 3. 外部開源與技術參考對標

本藍圖設計同時參考並對標了以下開源與社群實踐：
- **純文字通用 Schema 抽取小模型**：[`numind/NuExtract`](https://huggingface.co/numind)（驗證 0.5B–4B 純文字 SLM 在嚴格 Schema-following 抽取上的 Zero-shot 與低樣本微調潛力）。
- **輕量純 OCR 手寫／場景辨識**：`PP-OCRv5` ONNX + `RapidOCR` / `OnnxOCR`（在 CPU 上保留精準兩階段 Det+Rec BBox 且大幅強化中文手寫）。
- **地端零雲端 Schema + 檢核碼管線**：[`ArkNill/docpick`](https://github.com/ArkNill/docpick)（PaddleOCR + Ollama + check-digit 驗證）。
- **原文證據回溯稽核**：[`google/langextract`](https://github.com/google/langextract)（欄位級 source grounding 與互動式視覺稽核）。
- **跨文件比對場景參考**：[`AbdouSalamSisawo/CargoTrust-AI-Shipping-Verifier`](https://github.com/AbdouSalamSisawo/CargoTrust-AI-Shipping-Verifier)（Shipping Instruction vs. Draft Bill of Lading 差異偵測）。
