# Round 3 — Stage 6 加速優化報告：Phi-4-mini v3 推論 8.2× 加速與 QLoRA Merge Drift 根因根治

- **執行日期：** `2026-12-29`
- **分支：** `v2`
- **目標：** 解決 Stage 5 PK 觀察到的取捨困境——`Phi-4-mini v3` 準確率最高（**92.6% Leaf F1、10/10 完成**）但推論耗時過長（**140.5s**），而 `Qwen2.5-3B v3` 速度快（**10.5s**）但多品項與長信件準確率波動大（**81.0% F1、9/10 完成**）。透過推論加速讓 **`Phi-4-mini v3` 同時兼具高準確率（≥91%）與低延遲（<20s）**。
- **硬體環境：** Windows 11 · NVIDIA GeForce **RTX 5060 8 GB VRAM** (`sm_120`, Blackwell, Driver `610.88` / CUDA `13.3`) · 16 GB RAM · Ollama `0.17.7`
- **評測考卷：** `splits_dg_request_v1_r3_sparse/val_eval_full_gt.jsonl`（與 Stage 5 完全相同之 **N = 10 封嚴格未見驗證集**，0% 訓練洩漏）
- **原始摘要報表：**
  - 加速後正式成績單：[`training/reports/dg_request_v1_r3_phi4_nf4q8_bench.md`](../../../../training/reports/dg_request_v1_r3_phi4_nf4q8_bench.md)
  - Naive FP16 Merge 對照（失敗對照組）：[`training/reports/dg_request_v1_r3_phi4_gguf_bench.md`](../../../../training/reports/dg_request_v1_r3_phi4_gguf_bench.md)
  - Stage 5 Baseline PK 成績單：[`training/reports/dg_request_v1_r3_val_pk.md`](../../../../training/reports/dg_request_v1_r3_val_pk.md)

---

## 1. 最終成果總覽（10 封嚴格未見驗證集）

透過根治 **QLoRA NF4-to-FP16 Merge Drift** 並以官方 `llama.cpp` 轉換為 `Q8_0` GGUF 後直接由 **原生 Ollama (`:11434`)** 服務，成功達成 **8.2× 加速且維持 91.6% Leaf F1 與 10/10 完賽**，並完全省去額外的 Python PyTorch 伺服器（`:11435`）：

| Model Profile | 底座模型 / 授權 | 推論引擎與量化 | 完成率 | **Leaf F1 (Norm)** | Leaf P / R (Norm) | **Evidence Valid** | False Auto-Approve | **平均完成耗時** | 相對 Baseline 加速 | 平均 Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|
| **`dg-request-v1-lora-phi4mini-v3-q8`** *(🏆 新正式推薦)* | `Phi-4-mini` (3.8B / **MIT**) | **Ollama 原生 `Q8_0`** (`--dequantize-nf4` 合併 · `:11434` · 4.7 GB) | **10/10** | **91.6%** *(-1.0 pt)* | **96.1% / 87.5%** | **97.2%** | **50.0%** *(-20 pts)* | **17.2s** | **8.2× 快** | **1,088** *(完全一致)* |
| `dg-request-v1-lora-phi4mini-v3` *(Baseline)* | `Phi-4-mini` (3.8B / MIT) | PyTorch 4-bit NF4 + PEFT (`:11435`) | **10/10** | **92.6%** | 96.5% / 89.1% | **98.3%** | 70.0% | 140.5s | 1.0× | 1,088 |
| `dg-request-v1-lora-phi4mini-v3-q8` *(對照：Naive FP16 Merge)* | `Phi-4-mini` (3.8B / MIT) | Ollama `Q8_0` (未做 NF4 反量化合併) | 8/10 | 67.3% | 90.3% / 53.7% | 96.2% | 10.0% | 19.3s | 7.3× | 1,093 |
| `dg-request-v1-lora-phi4mini-v3-q4km` *(對照：Naive FP16 Merge)* | `Phi-4-mini` (3.8B / MIT) | Ollama `Q4_K_M` (未做 NF4 反量化合併) | 4/10 | 14.6% | 80.7% / 8.0% | 100.0% | 0.0% | 26.4s | 5.3× | 1,090 |
| `dg-request-v1-lora-qwen3b-v3` | `Qwen2.5-3B` (3.0B / Apache 2.0) | Ollama `Q4_K_M` (`format=null`) | 9/10 | 81.0% | 96.4% / 69.8% | 95.1% | 10.0% | 10.5s | 13.4× | 1,298 |
| `dg-request-v1-prompt-llama31` | `llama3.1:latest` (8B / Llama) | Ollama `Q4_K_M` (1-shot `format=schema`) | 10/10 | 83.4% | 79.9% / 87.1% | 88.8% | 0.0% | 139.5s | 1.0× | 5,588 |

### 關鍵勝利亮點
1. **速度從 140.5s → 17.2s（8.2× 加速；中位數 15.8s、最快 13.2s，純解碼達 ~88 tok/s）**：已逼近 `Qwen2.5-3B v3`（10.5s）體感，比 `llama3.1`（139.5s）快 **8.1 倍**。
2. **8 / 10 封未見文件與 PyTorch Baseline 達成 100.0% 完全同分**：包含所有棘手的多品項與超長信件（`2436CDB1` 95.1% 206.3s→25.6s、`8B4F3ADE` 95.6% 208.5s→27.7s、`BE1C6A70` 91.2% 132.8s→16.2s、`8E121402` 100.0% 113.1s→13.8s）。
3. **運維架構大幅簡化**：完全移除對本機 PyTorch FastAPI/HTTP 推論伺服器（`:11435`）的依賴，改由本機 **Ollama (`:11434`)** 統一管理與自動釋放 8 GB VRAM（僅佔 4.7 GB VRAM，無需手動 `/unload`）。
4. **保留 MIT 非中國開源合規優勢**：維持 Microsoft `Phi-4-mini-instruct` (MIT License) 底座。

---

## 2. 逐案明細對照（10 封未見驗證集）

| Doc ID | `Phi-4-mini v3` (PyTorch Baseline) | **`Phi-4-mini v3 (Q8_0)` (NF4-Merge 加速版)** | `Qwen2.5-3B v3` (Ollama Q4_K_M) | 相對 Baseline 加速 | 準確率差異 |
|---|---:|---:|---:|---:|---:|
| `DOC-20261226-1E7F8E97` | 89.8% · 134.5s | **85.7% · 15.8s** | 95.8% · 16.1s | **8.5×** | -4.1 pts |
| `DOC-20261226-BE1C6A70` | 91.2% · 132.8s | **91.2% · 16.2s** | 0.0% *(JSON 失敗)* · 20.4s | **8.2×** | **0.0 pt (完全一致)** |
| `DOC-20261226-C3BD6A4E` | 96.2% · 117.0s | **96.2% · 14.0s** | 96.2% · 8.8s | **8.3×** | **0.0 pt (完全一致)** |
| `DOC-20261226-D5C2E210` | 92.0% · 123.5s | **82.6% · 13.2s** | 92.0% · 9.9s | **9.4×** | -9.4 pts |
| `DOC-20261226-E2AE12C7` | 75.8% · 134.6s | **75.8% · 16.6s** | 72.7% · 11.1s | **8.1×** | **0.0 pt (完全一致)** |
| `DOC-20261228-053D8274` | 96.0% · 115.4s | **96.0% · 14.6s** | 98.0% · 9.4s | **7.9×** | **0.0 pt (完全一致)** |
| `DOC-20261228-2436CDB1` | 95.1% · 206.3s | **95.1% · 25.6s** | 74.2% · 9.8s | **8.1×** | **0.0 pt (完全一致)** |
| `DOC-20261228-8B4F3ADE` | 95.6% · 208.5s | **95.6% · 27.7s** | 68.4% · 12.2s | **7.5×** | **0.0 pt (完全一致)** |
| `DOC-20261228-8E121402` | 100.0% · 113.1s | **100.0% · 13.8s** | 100.0% · 8.5s | **8.2×** | **0.0 pt (完全一致)** |
| `DOC-20261228-C8069724` | 96.3% · 119.6s | **96.3% · 14.8s** | 92.3% · 8.7s | **8.1×** | **0.0 pt (完全一致)** |
| **總計 / 平均** | **92.6% · 140.5s** | **91.6% · 17.2s** *(中位數 15.8s)* | **81.0% · 10.5s** *(9/10)* | **8.2×** | **-1.0 pt** |

> 以上所有 10 封案件的 4 模型對比資料（`Phi-4-mini v3 (Q8_0)`、`Phi-4-mini v3 (PyTorch)`、`Qwen2.5-3B v3`、`llama3.1`）均已匯入本機 SQLite `model_extraction_runs`，可直接於線上介面 **`⚖ Model Compare`** 分頁逐欄檢視差異。

---

## 3. 工程調查歷程與核心技術發現（Root-Cause Analysis）

本次加速共系統性驗證了 **6 條推論引擎與量化路線**，最終定位並解決了關鍵的隱藏根因：

### 3.1 完整實驗矩陣

| # | 測試路線 | 單案速度 (`C3BD6A4E`) | 準確度 / 現象 | 結論 |
|---:|---|---|---|---|
| 1 | PyTorch 4-bit NF4 + PEFT (`serve_hf_chat.py`, Baseline) | 117.0s (~12 tok/s) | 10/10, **92.6% F1** | 基準對照組，動態 PEFT 層開銷高 |
| 2 | PyTorch `merged_fp16` 4-bit NF4 (移除 PEFT) | 76.6s (14.1 tok/s) | 與 Baseline **100% 逐 token 一致** | 僅加速 1.5×，仍遠慢於目標 (<20s) |
| 3 | **Naive FP16 Merge** → `llama.cpp` / Ollama `Q8_0` & `Q4_K_M` | 14–19s (77–79 tok/s) | 幻覺 `"reqNo":"300S"` + 結構扁平化 (`Q8_0` 掉到 **67.3% F1**，`Q4_K_M` 掉到 **14.6%**) | 曾一度懷疑為 GGUF/RoPE bug，後經路線 4–5 證偽 |
| 4 | **Naive FP16 Merge** → ONNX Runtime GenAI CUDA 12 (`0.11.4` / ORT `1.23.2`) | >180s Timeout (16% GPU) | 缺乏 Blackwell `sm_120` 原生 INT4 kernel | 不適用 RTX 5060 |
| 5 | **Naive FP16 Merge** → ONNX Runtime GenAI CUDA 13 (`0.20.0` / ORT `1.32.0` + `nvidia-cublas 13.x`) | **16.7s (92.7 tok/s INT4)** / **23.7s (65.0 tok/s INT8)** | **竟然與 `llama.cpp Q8_0` 產生完全一模一樣的 `"reqNo":"300S"` 錯誤與扁平 JSON！**（即便 Tokenizer IDs `1019 == 1019` 且 RoPE `cos/sin` cache 與 HF 100% 一致） | **關鍵破案線索！** 證明問題不在 GGUF 也不在 ONNX，而在 **權重合併本身** |
| 6 | PyTorch `torchao 0.18.0` INT8 + `torch.compile` | 編譯期 crash (`0xC0000005` in `torch_python.dll`) | Windows Triton + DynamicCache mutated-input 不穩定 | 放棄 |
| 7 | **🏆 `--dequantize-nf4` Merge** → `llama.cpp` `Q8_0` GGUF → **原生 Ollama (`:11434`)** | **14.0s (88.4 tok/s)**；10 案平均 **17.2s** | 單案 `1079 == 1079` tokens 精準一致；10 案 **10/10 完成、91.6% Leaf F1、97.2% Evidence Valid** | **正式採用！** |

### 3.2 破案根因：QLoRA NF4-to-FP16 Merge Drift（數學解析）

在測試路線 5（微軟自家的 ONNX Runtime GenAI CUDA 13 INT8）竟與完全獨立的 `llama.cpp Q8_0` 產出**逐字相同的錯誤**（`"reqNo":{"rawValue":"300S"}`）後，我們直接對 **未量化的 PyTorch BF16 / FP16** 執行 `merged_fp16` 控制組實驗，結果證實：**連未量化的 PyTorch BF16 與 FP16 本身在 `merged_fp16` 上也產出完全相同的 `"reqNo":"300S"`！**

根因如下：
1. 在 `train_qlora.py` 執行 QLoRA 訓練時，底座模型以 **4-bit NF4（Double Quant）** 載入，因此 LoRA 增量 $\Delta W = \frac{\alpha}{r} B A$ 實際上是在補償並協同適應 **NF4 反量化後的底座權重**：
   $$W_{\text{train}} = \text{dequant}_{\text{NF4}}(W_0) + \Delta W$$
2. 舊版 `merge_lora.py` 直接在 CPU 載入未量化的 `FP16` 底座權重並執行 `merge_and_unload()`：
   $$W_{\text{naive}} = W_0 + \Delta W = W_{\text{train}} - \epsilon_{\text{NF4}}, \quad \text{其中 } \epsilon_{\text{NF4}} = \text{dequant}_{\text{NF4}}(W_0) - W_0$$
3. 當 `W_naive` 被放回 PyTorch 4-bit NF4 推論時，重新量化恰好把 $-\epsilon_{\text{NF4}}$ 抵銷掉，造成「看起來沒壞」的假象；但一旦將 `W_naive` 匯出到任何**高精度推論格式**（未量化 BF16/FP16、GGUF `Q8_0`、ONNX `INT8`），殘差 $-\epsilon_{\text{NF4}}$ 不會被抵銷，導致 32 層激活累積偏移、JSON 結構崩壞。
4. **解法（`training/merge_lora.py --dequantize-nf4`）**：
   先以與訓練完全相同的 `BitsAndBytesConfig(load_in_4bit=True, bnb_4bit_quant_type="nf4", bnb_4bit_use_double_quant=True)` 載入底座，逐層呼叫 `bitsandbytes.functional.dequantize_4bit()` 還原出精確的 $\text{dequant}_{\text{NF4}}(W_0)$，再將 $\Delta W$ 以 `BF16` 疊加上去並存檔：
   $$W_{\text{exact}} = \text{dequant}_{\text{NF4}}(W_0) + \Delta W$$
   修復後，同一模型在 **Ollama `Q8_0`** 上立即從 **67.3% F1 (8/10)** 躍升至 **91.6% F1 (10/10)**，單案 `C3BD6A4E` 輸出與 PyTorch 基準 **1079 == 1079 token 完全一致**！

### 3.3 附帶修正的 2 項 Phi-4-mini GGUF 相容細節
1. **Tokenizer Metadata 相容**：`transformers 5.27.1` 預設將 `tokenizer_class` 寫成 `"TokenizersBackend"`，會導致 `llama.cpp` 的 `convert_hf_to_gguf.py` 找不到 tokenizer。`merge_lora.py` 現已自動從 HF Cache 還原官方 `tokenizer_config.json`、`tokenizer.json`、`added_tokens.json`、`special_tokens_map.json`。
2. **`partial_rotary_factor = 0.75`（`rope_factors_long` 維度 48 vs 64）**：Ollama 0.17.7 內建的 safetensors 轉檔器會誤判 `rope_factors_long.weight` 應為 64 維而報錯退出；改用官方 `llama.cpp` `convert_hf_to_gguf.py --outtype q8_0` 匯出正確 48 維 GGUF 後，再以 `Modelfile` 匯入 Ollama 即可 100% 正常運行。

---

## 4. 標準化重現與部署流程（Reproducible Runbook）

未來凡是使用 **QLoRA** 訓練出的 `Phi-4-mini`（或任何 4-bit NF4 微調模型），皆可透過以下 4 個步驟一鍵產出高速 Ollama `Q8_0` 推論模型：

### Step 1：以 `--dequantize-nf4` 合併 QLoRA 權重至 BF16
```powershell
$env:HF_HOME = "D:\hf_cache"
D:\llm_train_env\python.exe training/merge_lora.py `
  --base-model microsoft/Phi-4-mini-instruct `
  --adapter-dir training/outputs/dg_request_phi4_mini_v3/final_adapter `
  --output-dir training/outputs/dg_request_phi4_mini_v3/merged_nf4_bf16 `
  --dequantize-nf4
```

### Step 2：以官方 `llama.cpp` 轉換為 `Q8_0` GGUF
```powershell
D:\llm_train_env\python.exe training/outputs/llama_cpp_conv/convert_hf_to_gguf.py `
  training/outputs/dg_request_phi4_mini_v3/merged_nf4_bf16 `
  --outfile training/outputs/dg_request_phi4_mini_v3/dg_request_phi4_mini_v3_nf4.Q8_0.gguf `
  --outtype q8_0
```

### Step 3：註冊至原生 Ollama（`:11434`）
Modelfile 位於 [`training/modelfiles/dg_request_phi4_mini_v3.Modelfile`](../../../../training/modelfiles/dg_request_phi4_mini_v3.Modelfile)：
```powershell
ollama create dg-request-phi4-mini:v3-q8 -f training/modelfiles/dg_request_phi4_mini_v3.Modelfile
```

### Step 4：執行 10 封未見驗證集 Benchmark 並匯入 UI 對比表
```powershell
D:\llm_train_env\python.exe training/run_benchmark.py `
  --benchmark training/reports/splits_dg_request_v1_r3_sparse/val_eval_full_gt.jsonl `
  --spec-json config/schemas/dg_request_v1/spec.json `
  --api-url http://127.0.0.1:5106 `
  --profiles dg-request-v1-lora-phi4mini-v3-q8 `
  --output-dir training/reports `
  --report-name dg_request_v1_r3_phi4_nf4q8_bench

D:\llm_train_env\python.exe scripts/import_pk_runs.py `
  --report training/reports/dg_request_v1_r3_phi4_nf4q8_bench.json `
  --source-tag round3_phi4_nf4q8
```

---

## 5. 上線設定與後續建議

- **正式模型設定**：[`config/models/model_registry.json`](../../../../config/models/model_registry.json) 已將 **`dg-request-v1-lora-phi4mini-v3-q8`** 設為 **`ACTIVE`**（原生 Ollama `:11434`，無須啟動額外 Python server），線上 UI 的 **`Live Dry-Run`** 下拉選單與 **`⚖ Model Compare`** 分頁皆已同步支援。
- **下一步建議（方案二＋方案三銜接）**：
  1. **防誤放行閘門（最高優先）**：雖然 `False Auto-Approve` 已從 70% 降至 50%，但在補上 C# 確定性「多品項／多航段計數檢查」與「關鍵非必填欄位缺失預警」前，建議維持 `DG_REQUEST_V1` 全件進入 Review Console 人工快審（搭配 17 秒出稿 + 91.6% 準確率）。
  2. **資料飛輪補強**：針對少數誤差案件（`E2AE12C7` 雙品項、`D5C2E210` `TSL_TEMPLATE_B`、`1E7F8E97`），透過 Review Console 累積人工修正樣本進入 Round 4 訓練，即可進一步把 `Phi-4-mini (Q8_0)` 推向 **95%+ F1**。
