# Phase V2-6 Round 3：`DG_REQUEST_V1` 雙模型 QLoRA 訓練與評測計畫

> **建立日期：** 2026-12-28  
> **分支：** `v2`  
> **承接基礎：** [`docs/reports/dg_request_v1/round1_2_experiment_log.md`](../reports/dg_request_v1/round1_2_experiment_log.md)（Round 1–2 實驗紀錄）  
> **目前狀態：** 計畫已定稿保存，**待指示後啟動執行**。

---

## 0. 本輪核心決策與目標

1. **雙模型同步微調比較（不測 `qwen2.5-coder`）**：
   - **候選 A**：`Qwen/Qwen2.5-3B-Instruct`（3.0B / Apache 2.0，透過 Ollama Q4_K_M 部署，關閉 `format: "json"`）
   - **候選 B**：`microsoft/Phi-4-mini-instruct`（3.8B / MIT 非中國開源，透過本機輕量 PyTorch/Transformers 服務部署，100% 對齊 HF tokenizer，避開 Ollama GGUF 相容性雷區）
   - **對照基準**：`llama3.1:latest`（8B，純 Prompt 1-shot，不微調）
2. **將 `TSL_TEMPLATE_B` 正式納入 Round 3 訓練**：
   - 經實際掃描 `DG testing/mail/` 全部 **220 封 `.msg`**，內容實際分佈僅有 3 種版型：`TSL_TEMPLATE_A`（151）、`SITC_TEMPLATE_A`（54）、`TSL_TEMPLATE_B`（15），無第 4 種版型（其中包含 34 封 `RE_`/`FW_`/`答复_` 串信與 12 封 `(1)`/`(2)`/`(4)` 副本）。
   - 本輪將 3 種版型全面納入訓練並各自切出獨立驗證集（Seen-Template Val），同時保留 Round 2 的舊考卷作為跨輪縱向對比；待未來取得第 3 家船公司信件後，再建立新的 Out-of-Template（未見版型）考卷。
3. **先修量尺與推論瓶頸，再清洗擴充資料與重練**：
   - 修正 Round 2 發現的評分失真、GT 雜訊污染、Ollama `format: "json"` 逾時與 8GB VRAM 顯存切換問題，確保 Round 3 成績單客觀可信。

### 0.1 執行容錯與 GitHub 階段回報紀律
- **訓練每 30 分鐘自動存檔（Checkpoint 保護＋斷點續訓）**：
  - 在 `training/train_qlora.py` 新增計時存檔 Callback（`save_every_minutes: 30`），無論訓練跑到哪個 Epoch，只要距離上次存檔超過 **30 分鐘**即在該 step 結束時自動儲存 LoRA Adapter + Optimizer / Scheduler / Trainer 狀態，並支援 `--resume-from-checkpoint` 斷點續訓，確保臨時當機、斷電或中斷最多只損失 30 分鐘內進度。
  - 同時保留每個 Epoch 的評估與 `best_model` 備份（避免被 `save_total_limit` 覆蓋掉最佳權重）。
- **每完成一個 Stage 即寫報告並 Push 上 GitHub 供檢查（依 Schema 與輪次分類存放）**：
  - 每做完一個 Stage（Stage 0 ～ Stage 5），均產出獨立報告並按「`docs/reports/<schema>/<round>/`」分類存放，避免根目錄 `docs/` 雜亂：
    - `docs/reports/dg_request_v1/round3/stage_0_backup.md`
    - `docs/reports/dg_request_v1/round3/stage_1_tooling_and_baseline.md`
    - `docs/reports/dg_request_v1/round3/stage_2_dataset_and_guideline.md`
    - `docs/reports/dg_request_v1/round3/stage_3_sparse_json.md`
    - `docs/reports/dg_request_v1/round3/stage_4_training.md`
    - `docs/reports/dg_request_v1/round3/stage_5_benchmark_pk.md`
    - *(未來導入 OOG 時即對應存放於 `docs/reports/oog_v1/round1/`，依此類推。)*
  - 每次 Stage 完成即連同該階段程式碼改動 `git commit` 並 **`git push origin v2`** 至 GitHub，待你檢閱確認後再進入下一個 Stage。
  - **資安防護**：真實船公司 Email、SQLite DB、大型模型權重檔、`*_tables.md` 逐筆商業明文報表一律維持 `.gitignore` 僅留本機，推送上 GitHub 的報告僅放指標、統計數據與技術改動摘要。

---

## Stage 0：環境備份與基準鎖定（動手前第一步）

- [x] 備份目前 SQLite 資料庫（`backend/src/DocExtraction.Api/data/doc_engine.db`）至安全備份檔，避免清洗 GT 或批次匯入時誤傷既有 33 封人工核准資料。
- [x] 保留 Round 2 的 `training/reports/splits_dg_request_v1/` 與 `dg_request_v1_*_v2.json` 報表快照，供 Round 3 進行跨輪縱向比較。
- [x] **Stage 0 完成報告**：紀錄備份路徑與基準快照摘要，寫成 Stage 0 報告（[`stage_0_backup.md`](../reports/dg_request_v1/round3/stage_0_backup.md)）並 `git push` 至 GitHub 待檢閱。

---

## Stage 1：評測器、資料匯出器、推論與驗證修復

### 1.1 修正 Benchmark 評分腳本（`training/run_benchmark.py`）
- [x] **改為逐格非空指標（Leaf-Level Precision / Recall / F1）**：取代目前「頂層 9 Key、空值灌水、子表全對才給 1 分」的失真算法（舊 Top-9 指標可保留為輔助欄位，但不作為主評分）。
- [x] **雙軌數值比對**：同時呈現「嚴格字面逐格 F1」與「數值正規化逐格 F1（忽略千分位逗號與小數尾零，如 `8,360.000` == `8360`）」。
- [x] **修正 Timeout 耗時歸零 Bug**：`CLIENT_TIMEOUT_OR_ERROR` 不再記為 `0 ms` 拉低平均，報表拆分顯示「完成率（`Completed N/M`）」、「完成件平均耗時」與「總計耗時」。
- [x] **修正 Evidence Valid 計算漏洞**：
  - 只計入 `spec.json` 定義的合法欄位，排除模型亂塞的非法 key。
  - 逾時失敗件不再被分母靜默排除。
- [x] **修正 `blocking_issue_count` 與 `Mode = —` Bug**：
  - 直接讀取後端回傳的 `validation.blockingErrorCount`（解決 C# `severity` enum 數字比對 `"BLOCKING"` 永遠為 `0` 的問題）。
  - `inference_mode` / `model_name` 改取第一個非空樣本，不再只看 `items[0]`。
- [x] **重算 Round 2 基準線**：用修好的腳本直接重算既有的 `dg_request_v1_val_v2.json` 與 `dg_request_v1_locked_v2.json`，留下真實基準分數。

### 1.2 修正 Dataset Exporter（`training/export_dataset.py`）
- [x] **遞迴清除 UI 雜訊鍵**：匯出 JSONL 前遞迴移除 Review UI 寫入的 `"origin"` 鍵（解決目前 27/33 封污染問題）。
- [x] **同案件去重（Deduplication）**：切分 Train / Val 前，強制依 `(BookingRef / S/O)` 歸組，避免同筆申請的 `RE_` / `FW_` / `(1)` 副本同時落入 Train 與 Val 造成近重複洩漏。
- [x] **支援 Sparse JSON 匯出模式**（搭配 Stage 3，由參數開關控制）。

### 1.3 後端推論與驗證強化（C# Backend）
- [x] **允許真正關閉 `format: "json"`**（`OllamaExtractionProvider.cs`）：
  - 目前預設值寫死 `object? formatObj = "json"`，導致即使 `useJsonSchemaFormat: false` 仍觸發 Ollama CPU grammar 掃描拖慢 6–7×。
  - 改為支援在 `ModelProfile` 中明確設定不傳 `format`（`null`），並強化 `TryExtractValidJsonObject` 的輕量 JSON 抽離與常見結尾括號修復（讓微調模型推論從 ~96–260s 降至 ~15–25s）。
- [x] **支援 Per-Profile `baseUrl` 覆寫**（`ModelProfile`、`ExtractionRequest`、`OllamaExtractionProvider.cs`）：
  - 讓 `Qwen` / `llama3.1` 繼續打本機 Ollama（`http://127.0.0.1:11434`），而 `Phi-4-mini` 可直接路由至本機 PyTorch 推論服務（例如 `http://127.0.0.1:11435`）。
- [x] **驗證器嚴格度檢查**（`DeterministicValidator`）：
  - 確認「缺少必填子表（如 `containers` / `goods`）」與「出現 `spec.json` 外的未知 key」均能確實產出 `BLOCKING` error，阻擋結構錯位件誤過關。

### 1.4 `Phi-4-mini` 本機推論服務與 8GB VRAM 防 OOM 機制
- [x] **新增本機輕量 PyTorch/Transformers 推論服務**（`training/serve_hf_chat.py`）：
  - 提供相容 Ollama `/api/chat` 的端點，直接載入 `Phi-4-mini` HF 權重（4-bit 或 BF16）與訓練同一套 HF tokenizer，徹底消除 Ollama GGUF 轉換器與 BPE 偏差。
- [x] **8GB RTX 5060 顯存安全切換**：
  - `run_benchmark.py` 切換評測 Profile 前，對 Ollama 送 `keep_alive: 0` 釋放顯存；PyTorch 服務提供 `/unload` 端點於切換時釋放 GPU VRAM，防止雙服務互搶 8GB VRAM 造成 CUDA OOM。

### 1.5 回歸測試
- [x] 補齊上述修改的單元測試，並執行 `dotnet test` 與 `pytest` 確保既有 V1 / V2 全部維持全綠。
- [x] **訓練斷點防呆升級**（`training/train_qlora.py`）：實作 30 分鐘定時自動存檔 Callback（`save_every_minutes: 30`）與 `--resume-from-checkpoint` 續訓支援，確保 Stage 4 訓練過程每半小時自動落盤。
- [x] **Stage 1 完成報告**：撰寫 Stage 1 成果報告（[`stage_1_tooling_and_baseline.md`](../reports/dg_request_v1/round3/stage_1_tooling_and_baseline.md)）並 `git push` 至 GitHub 待檢閱。

---

## Stage 2：標註準則統一與黃金資料擴充（33 → ~75 封）

### 2.1 先統一現有 33 封 GT 的標註規範
- [x] **`reqNo`**：明確定義填寫規則（例如：僅信件明列 `S/O` / `Shipper ref no.` / `DG Ref. No.` 時填入，無則 `NOT_FOUND`；修正 `TSL_TEMPLATE_A` 中 3 封填 `"1"` 與 11 封填 Booking No 打架的問題）。
- [x] **`marinePollutant`**：統一格式（對齊下游 Oracle `REQUEST_MP` 規範，例如統一為 `Y`/`N` 或依原文保留）。
- [x] **`grossWeight` / `netWeight`**：統一數值格式（建議去千分位逗號，方便後續寫入 Oracle 數值欄）。
- [x] **`outerPkgType`**：統一只填包裝類型（如 `DRUMS`、`PKGS`、`ISO TANK`、`Unpackaged`），不混入數量前綴。
- [x] **補齊邊界規則**：
  - 確認 SITC 偶發「`Booking ref no.` 空白、僅有 `S/O`」之合法申請件處理方式（評估調整 `spec.json` 必填規則或改為 `bookingRef` / `reqNo` 至少擇一必填）。
  - 確認 `EMPTY UNCLEAN`、`SOC/MEGC` 罐櫃之 `containerType` / `goodsAddInfo` 填法。
- [x] **修正零星錯誤 Evidence**：清查並修正既有 33 封中少數人工改值後貼錯的 quote。

### 2.2 去重後分層補審擴充資料集
先對 `DG testing/mail/` 220 封做同案件（Booking No / S/O）去重（排除重複 `RE_`/`FW_`/`(1)` 副本），再透過 `import_dg_emails.py` 補審至約 **70–75 封**獨立黃金案件：

| 版型 (`template_group`) | 總檔數 | 目前已核 | Round 3 目標已核 | Train / Val 切分建議 |
|---|---:|---:|---:|---|
| `TSL_TEMPLATE_A` | 151 | 14 | **31 封**（實際達成，含多品項／多航段） | Train 25 + Val 6 |
| `SITC_TEMPLATE_A` | 54 | 12 | **28 封**（實際達成） | Train 22 + Val 6 |
| `TSL_TEMPLATE_B` | 15 | 7 | **13 封**（實際達成） | **Train 10 + Val 3** |
| **合計** | **220** | **33** | **72 封** | **Train 57 / Val 15** |

- [x] **Stage 2 完成報告**：撰寫標註規範統整、去重統計與 Train / Val 切分統計報告（[`stage_2_dataset_and_guideline.md`](../reports/dg_request_v1/round3/stage_2_dataset_and_guideline.md)）並 `git push` 至 GitHub 待檢閱。

---

## Stage 3：導入 Sparse JSON 輸出協議（精簡輸出、防超長截斷）

- [x] **解決痛點**：`goods` 單列 28 欄中有大量空值，輸出完整 `NOT_FOUND` 物件會浪費 >50% output tokens、拖慢推論且提高 3B 模型漏括號機率。
- [x] **實作方式（零破壞性、新舊模型隔離）**：
  1. 在 `ModelProfile` 新增 `outputFormat: "full" | "sparse"`（既有模型維持 `"full"`，Round 3 微調模型設為 `"sparse"`）。
  2. `PromptAssemblyService.BuildMinimalSystemHeader(...)` 與 `export_dataset.py` 在 Sparse 模式下使用獨立標頭 `MODE=EVIDENCE_STRICT_SPARSE`，徹底防止新舊模型 Train-Serve Skew。
  3. 訓練資料匯出時省略所有 `NOT_FOUND` 空欄位（只保留 `PRESENT` 欄位與有資料的子表列）；C# 後端收到 Sparse JSON 後自動依 `spec.json` 補回完整 `NOT_FOUND` 結構，下游驗證器、Review UI、Outbox 寫表完全不需改動。
- [x] **Stage 3 完成報告**：撰寫 Sparse JSON 前後 token 長度對比與單元測試驗證報告（[`stage_3_sparse_json.md`](../reports/dg_request_v1/round3/stage_3_sparse_json.md)），並 `git push` 至 GitHub 待檢閱。

---

## Stage 4：Round 3 雙模型同條件 QLoRA 訓練（RTX 5060 8GB）

使用同一份乾淨的 `train.jsonl`（~58 封，3 種版型）與 `val.jsonl`（~15 封，3 種版型各 ~5 封）：

| 項目 | 候選 A：`Qwen2.5-3B v3` | 候選 B：`Phi-4-mini v3` | 對照組：`llama3.1` |
|---|---|---|---|
| Base Model | `Qwen/Qwen2.5-3B-Instruct` | `microsoft/Phi-4-mini-instruct` | `llama3.1:latest` (8B) |
| 授權 / 來源 | Apache 2.0 | MIT（非中國） | Llama 3.1 License |
| 訓練設定 | 4-bit QLoRA, `r=16`, `all-linear`, Assistant-Only Loss, `cutoff_len=4096`, `6–8 epochs`, `load_best_model_at_end=true` | 同左（完全一致條件） | 無微調（純 Prompt 1-shot） |
| 輸出模式 | Sparse JSON (`MODE=EVIDENCE_STRICT_SPARSE`) | Sparse JSON (`MODE=EVIDENCE_STRICT_SPARSE`) | Full JSON (`format: schema`) |
| 推論通道 | Ollama (`:11434`, `format=null`) | 本機 PyTorch HF Server (`:11435`) | Ollama (`:11434`) |
| 容錯備份 | **每 30 分鐘自動存 Checkpoint**（`save_every_minutes: 30`）＋每 Epoch 評估＋斷點續訓 | 同左（每 30 分鐘自動存 Checkpoint＋斷點續訓） | — |

- [x] **Stage 4 完成報告**：撰寫雙模型訓練收斂曲線（[`stage_4_training.md`](../reports/dg_request_v1/round3/stage_4_training.md)，含 `train_loss` / `eval_loss`、耗時、最佳 Epoch、Checkpoint 備份紀錄）並 `git push` 至 GitHub 待檢閱。

---

## Stage 5：公平 PK 驗收與後續銜接

### 5.1 評測考卷與驗收門檻
使用修好的 `run_benchmark.py` 同場評測 `Qwen2.5-3B v3`、`Phi-4-mini v3`、`llama3.1 1-shot`（加測 Round 2 舊考卷做縱向對照）：

| 指標 | Round 3 達標門檻（Seen-Template Val, ~15 封） |
|---|---|
| 完成率（0 Timeout） | **100%** |
| 逐格非空 F1（數值正規化） | **≥ 90%** 且明確高於 `llama3.1` 1-shot |
| Evidence Valid（合法欄位） | **≥ 95%** |
| False Auto-Approval Rate | **0.0%**（安全底線） |
| 平均推論耗時 | **< 25 秒 / 封** |

- [x] **Stage 5 完成報告**：撰寫 Round 3 三模型最終 PK 成績單（[`stage_5_benchmark_pk.md`](../reports/dg_request_v1/round3/stage_5_benchmark_pk.md)，含 Round 2 → Round 3 跨輪進步對比、誤差分析與上線建議）並 `git push` 至 GitHub 待檢閱。

### 5.2 達標後下一步（V2-6 後續）
1. 將勝出模型於 `config/models/model_registry.json` 升格為 `ACTIVE`。
2. **新船公司擴充與 Out-of-Template 考卷**：取得第 3 家以上船公司 DG 信件後，先鎖定一批當作全新未見版型考卷驗收泛化能力，再按資料飛輪補審重訓。
3. **正式 Oracle RPA 表對接**：確認 `IMDG.POWER_AUTOMATE_DGREQUEST_*` 的 Oracle 連線寫入、主鍵取號、以及 `REQUEST_VESSEL`（4 碼船代）、`REQUEST_OPERATOR`、`REQUEST_MP` 等代碼轉換規則。
4. **導入正式 OOG**：取得 OOG 正式 DDL 後，依相同流程建立獨立 Schema Pack 與專屬 QLoRA 模型。
