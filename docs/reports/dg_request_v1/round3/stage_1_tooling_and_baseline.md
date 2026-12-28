# Round 3 — Stage 1 報告：工具鏈修復、推論通道打通與 Round 2 真實基準線

- **執行日期：** `2026-12-29`
- **分支：** `v2`
- **目標：** 修正 Benchmark 計分失真並重算 Round 2 真實基準、清除資料匯出器 UI 污染與實作同案件去重、打通 `format=null` 高速推論與 `Phi-4-mini` 本機 PyTorch 推論通道、並替訓練腳本加上每 30 分鐘自動存 Checkpoint 與斷點續訓。

---

## 1. 本階段完成項目摘要

### 1.1 Benchmark 評測器升級（`training/run_benchmark.py`）
- **逐格非空 Precision / Recall / F1**：新增 `compare_leaf_cells()`，以最佳化列對齊（greedy row alignment）比對實際有值格子，不再被空欄位灌水或整張子表連坐歸零；同時提供 **嚴格字面（Strict）** 與 **數值正規化（Norm，忽略千分位逗號與小數尾零）** 兩組 F1。
- **Schema 感知 Evidence Valid**：`count_present_fields()` 核對 `spec.json` 合法欄位集合，模型塞入未知／錯位欄位不再被算成合法證據；同步輸出 `Evidence E2E` 以反映逾時失敗件的實際覆蓋缺口。
- **修正耗時、Mode 與 Blocking Count Bug**：
  - 逾時或錯誤改記真實 wall-clock 耗時，報表獨立呈現 `Completed (N/M)` 與 `Avg Completed Latency`。
  - `blocking_issue_count` 改優先讀取後端 `validation.blockingErrorCount`（並相容 `BLOCKING_ERROR` 字串／enum）。
  - `inference_mode` / `model_name` 改取第一個非空樣本，修復 `Mode = —` 顯示問題。
- **新增離線重算與顯存切換**：支援 `--recompute <report.json>` 離線重算歷史報表，以及 `--unload-ollama-url` / `--unload-hf-url` 於 Profile 切換時釋放 8GB VRAM。

### 1.2 Dataset Exporter 升級（`training/export_dataset.py`）
- **遞迴清除 UI 雜訊**：`sanitize_extraction_json()` 預設遞迴刪除 Review UI 注入的 `"origin"` 鍵（解決 Round 2 中 27/33 封訓練／黃金資料污染）。
- **同案件去重與分層切分**：新增 `extract_case_dedup_key()`、`deduplicate_by_case()` 與 `stratified_case_split()`，依 `(target_schema, bookingRef/bookingNo/reqNo)` 歸組，杜絕同張申請單的 `RE_`/`FW_`/`(1)` 副本跨 Train / Val 洩漏。
- **預留 Sparse JSON 協議**：支援 `--output-format sparse`（對應標頭 `MODE=EVIDENCE_STRICT_SPARSE`），留待 Stage 3 與 C# 後端自動補齊對接。

### 1.3 後端推論與驗證強化（C# Backend）
- **真正關閉 Ollama `format: "json"`**：於 `ModelProfile` / `ExtractionRequest` 新增 `useJsonFormat`（`bool?`），當 `useJsonSchemaFormat: false` 且 `useJsonFormat: false` 時，`OllamaExtractionProvider` 送出 `Format = null`（JSON 序列化直接省略 `"format"`），徹底避開 Ollama CPU grammar 掃描瓶頸。
- **輕量 JSON 抽離與容錯**：`TryExtractValidJsonObject()` 新增平衡大括號 `{ ... }` 抽離與尾逗號清理，確保 `format = null` 模式下仍能穩定解析微調輸出。
- **Per-Profile `baseUrl` 路由**：`ModelProfile` 新增可選 `baseUrl` 覆寫（已於 `config/models/model_registry.json` 將 `dg-request-v1-lora-phi4mini-v2` 指向 `http://127.0.0.1:11435`，並將兩個 Round 2 LoRA profile 設為 `useJsonFormat: false`）。
- **驗證器確認**：已核查 `DeterministicValidator.cs`（L143–L155 與 L433–L445），確認後端原本即會將未知 Root 鍵、子表非法鍵與缺必填子表標記為 `ValidationSeverity.BLOCKING_ERROR`；先前報表顯示 `0` 純為舊版 `run_benchmark.py` 比對字串 `"BLOCKING"` 造成的顯示 Bug，已於 1.1 修復。

### 1.4 `Phi-4-mini` 本機 PyTorch 推論服務（`training/serve_hf_chat.py`）
- 建立零額外依賴（stdlib `ThreadingHTTPServer` + 現有 PyTorch / Transformers / bitsandbytes 環境）的 Ollama 相容 `/api/chat` 服務。
- 支援懶載入（未呼叫前佔用 0 MB VRAM）、4-bit NF4 載入（或直掛 PEFT LoRA adapter）、使用與訓練 100% 相同的 HuggingFace tokenizer，並提供 `POST /unload` 釋放 8GB RTX 5060 顯存。

### 1.5 訓練每 30 分鐘自動存檔與斷點續訓（`training/train_qlora.py`）
- 新增 `PeriodicTimeSaveCallback`（預設 `save_every_minutes: 30.0`，可用 `--save-every-minutes` 覆寫），每 30 分鐘自動儲存完整 Trainer Checkpoint（LoRA Adapter + Optimizer + Scheduler 狀態）。
- 新增 `BestAdapterBackupCallback`，每逢 `eval_loss` 創新低立即備份至 `<output_dir>/best_adapter/`，避免被 `save_total_limit`（預設調升至 `4`）覆蓋。
- 新增 `--resume-from-checkpoint <path|auto>` 支援斷點自動續訓。

---

## 2. Round 2 真實基準線（修正評測器離線重算結果）

以下直接以修正後的 `run_benchmark.py --recompute` 搭配 `config/schemas/dg_request_v1/spec.json` 重算 Round 2 既有的評測輸出（作為 Round 3 的客觀對照起點）：

### 2.1 Held-Out Validation Set（`val_v2`, N = 4, Seen Templates）

| Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | 舊 Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `dg-request-v1-lora-qwen3b-v2` | `finetuned` | 4/4 | **85.2%** | 91.3% / 79.8% | 85.2% | 80.6% | 89.4% | 76.2% | 0.0% | 96.2s | 1,187 |
| `dg-request-v1-prompt-llama31` | `prompt` | 4/4 | **83.5%** | 80.0% / 87.4% | 83.5% | 63.9% | 88.5% | 88.5% | 0.0% | 121.8s | 5,480 |

> **基準解讀**：校正後，`qwen3b-v2` 在已見版型上實際領先 `llama3.1` **+1.7 pts Leaf F1**（而非舊報表誇大的 +16.7 pts）——其 Precision 明顯較高（91.3% vs 80.0%，少誤填），但 Recall 較低（79.8% vs 87.4%，漏抽了多品項／多航段的第 2 列）。

### 2.2 Out-of-Template Locked Test（`locked_v2`, N = 7, Unseen `TSL_TEMPLATE_B`）

| Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | 舊 Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |
|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| `dg-request-v1-lora-qwen3b-v2` | `finetuned` | 2/7 | **17.5%** | 41.4% / 11.1% | 17.5% | 12.7% | **44.8%** *(舊誤報 93.1%)* | **11.8%** | 0.0% | **127.1s** *(舊誤報 36.3s)* | 1,480 |
| `dg-request-v1-prompt-llama31` | `prompt` | 7/7 | **84.5%** | 80.1% / 89.3% | 77.5% | 57.1% | 89.2% | 89.2% | 0.0% | 128.2s | 5,903 |

> **基準解讀**：校正後所有異常數字皆恢復真實——`qwen3b-v2` 的 Mode 修復為 `finetuned`、完成件耗時修復為 `127.1s`、非法欄位剔除後 Evidence Valid 從失真的 93.1% 校正回 `44.8%`（E2E `11.8%`）；`llama3.1` 在數值正規化後真實 Leaf F1 達 `84.5%`（Recall `89.3%`），是 Round 3 雙模型必須正面擊敗的明確目標（目標 **≥ 90% Leaf F1** 且耗時 **< 25s**）。

---

## 3. 回歸測試驗證結果（全綠）

| 測試套件 | 結果 | 備註 |
|---|---:|---|
| Python 語法檢查（`py_compile` 4 支訓練／評測／推論腳本） | **PASS** | `run_benchmark.py`, `export_dataset.py`, `train_qlora.py`, `serve_hf_chat.py` |
| Python 單元測試（`training/tests/test_flywheel_and_benchmark.py`） | **4 / 4 PASS** (0.19s) | 新增 `"origin"` 清洗、Sparse JSON、去重分層切分、逐格 F1、非法證據扣分、Timeout 與 `find_latest_checkpoint` 測試 |
| C# 單元測試（`DocExtraction.Tests.Unit`） | **81 / 81 PASS** (1s) | 新增 `UseJsonFormatOverride=false` 省略 `"format"`、`BaseUrlOverride` 路由與 JSON 容錯抽離測試 |
| C# 整合與端到端測試（`DocExtraction.Tests.Integration`） | **38 / 38 PASS** (3.14m) | 含真實 Ollama 抽取與 PaddleOCR 端到端測試，既有 V1/V2 零破壞 |

---

## 下一步（待檢閱後啟動 Stage 2）
- 檢閱本報告與上述 Round 2 真實基準線。
- 確認 **Stage 2** 四項 GT 標註準則（`reqNo`、`marinePollutant`、`grossWeight`/`netWeight`、`outerPkgType` 與 `bookingRef` 空白情境），即可開始清洗現有 33 封並從剩餘 187 封（去重後）補審擴充至 ~73 封黃金資料。
