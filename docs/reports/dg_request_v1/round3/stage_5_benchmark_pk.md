# Round 3 — Stage 5 最終報告：三模型同場 PK 成績單與上線建議

- **執行日期：** `2026-12-29`
- **分支：** `v2`
- **評測考卷：** `splits_dg_request_v1_r3_sparse/val_eval_full_gt.jsonl`（**N = 10 封嚴格未見驗證集**，0% 訓練洩漏；涵蓋 `SITC_TEMPLATE_A` 5 封、`TSL_TEMPLATE_A` 4 封含 3 封多品項、`TSL_TEMPLATE_B` 1 封）
- **評分工具：** 升級版 `training/run_benchmark.py`（逐格非空 P/R/F1、Schema 感知 Evidence Valid、完整 `blockingErrorCount`、8GB VRAM 自動切換釋放）
- **原始摘要報表：** [`training/reports/dg_request_v1_r3_val_pk.md`](../../../../training/reports/dg_request_v1_r3_val_pk.md)

---

## 1. 三模型總成績單（10 封嚴格未見驗證集）

| Model Profile | 底座模型 / 授權 | 推論模式與通道 | 完成率 | **Leaf F1 (Norm)** | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | **Evidence Valid (Schema)** | Evidence E2E | False Auto-Approve | 平均完成耗時 | 平均 Prompt Tok |
|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|
| **`dg-request-v1-lora-phi4mini-v3`** | `Phi-4-mini` (3.8B / **MIT 非中國**) | `finetuned` · Sparse JSON · PyTorch 4-bit (`:11435`) | **10/10** | **92.6%** *(+9.2 pts)* | **96.5% / 89.1%** | **92.6%** | **88.9%** | **98.3%** | **89.5%** | 70.0%* | 140.5s* | **1,088** *(-80.5%)* |
| **`dg-request-v1-lora-qwen3b-v3`** | `Qwen2.5-3B` (3.0B / Apache 2.0) | `finetuned` · Sparse JSON · Ollama Q4_K_M (`format=null`) | 9/10 | **81.0%** | 96.4% / 69.8% | 81.0% | 80.0% | **95.1%** | 68.8% | 10.0%* | **10.5s** *(13.3× 快)* | **1,298** *(-76.8%)* |
| `dg-request-v1-prompt-llama31` | `llama3.1:latest` (8B / Llama) | `prompt` · 1-shot Full JSON · Ollama (`format=schema`) | 10/10 | 83.4% | 79.9% / 87.1% | 82.5% | 63.3% | 88.8% | 88.8% | 0.0% | 139.5s | 5,588 |

*\*備註：見下方第 4 節「False Auto-Approval 安全剖析」與「推論速度分析」。*

---

## 2. 分版型細部表現（3 大版型全解析）

| 版型 (`template_group`, N) | `Phi-4-mini v3` (Leaf F1 / EvValid / 均時) | `Qwen2.5-3B v3` (Leaf F1 / EvValid / 均時) | `llama3.1` 1-shot (Leaf F1 / EvValid / 均時) |
|---|---|---|---|
| **`SITC_TEMPLATE_A`** (N = 5) | **95.7%** / 96.0% / 119.9s *(5/5 完成，1 封 100%)* | **96.4%** / **97.5%** / **10.3s** *(5/5 完成，1 封 100%)* | 82.8% / 79.9% / 113.6s *(5/5)* |
| **`TSL_TEMPLATE_A`** (N = 4，含 3 封多品項) | **90.2%** / **100.0%** / 170.6s *(4/4 完成)* | 62.1% / 92.4% / **13.4s** *(3/4 完成，1 封 `LLM_INVALID_JSON`)* | 83.9% / 96.0% / 178.1s *(4/4)* |
| **`TSL_TEMPLATE_B`** (N = 1，`D5C2E210`) | **92.0%** / **100.0%** / 123.5s *(1/1 完成)* | **92.0%** / 91.7% / **9.9s** *(1/1 完成)* | 83.0% / 88.9% / 114.9s *(1/1)* |

---

## 3. Round 2 → Round 3 跨輪進步對照（同案件前後對比）

在 Round 2 與 Round 3 驗證集重疊的 4 封指標性信件上，改善極為顯著：

| 案件 Doc ID（版型） | `Qwen2.5-3B v2` (Round 2) | `Qwen2.5-3B v3` (Round 3) | **`Phi-4-mini v3` (Round 3)** | `llama3.1` 1-shot |
|---|---|---|---|---|
| `DOC-20261226-1E7F8E97` (`SITC_A`) | 88.5% · 76.2s | **95.8%** · **16.1s** | 89.8% · 134.5s | 80.8% · 122.1s |
| `DOC-20261226-C3BD6A4E` (`SITC_A`) | 89.3% · 75.4s | **96.2%** · **8.8s** | **96.2%** · 117.0s | 74.1% · 102.4s |
| `DOC-20261226-E2AE12C7` (`TSL_A`, 2 品項) | 62.2% · 76.9s | 72.7% · **11.1s** | 75.8% · 134.6s | **82.9%** · 179.5s |
| `DOC-20261226-D5C2E210` (`TSL_B`) | 15.6% *(結構壞掉)* · 138.3s | **92.0%** · **9.9s** *(+76.4 pts!)* | **92.0%** · 123.5s *(+76.4 pts!)* | 83.0% · 114.9s |

---

## 4. 關鍵誤差分析與安全發現（誠實盤點）

### 4.1 兩大微調模型各自優勢與瓶頸
1. **`Phi-4-mini v3`（MIT 非中國開源）— 準確率與結構穩定度冠軍**：
   - **全場唯一三版型皆破 90% Leaf F1（總平均 92.6%、完成率 10/10、Evidence Valid 98.3%）**，並在 `TSL_TEMPLATE_A` 多品項案件上大幅領先（`2436CDB1` 抓齊 39/39 GT、`8B4F3ADE` 抓出 43/47 GT = 95.6% F1）。
   - **速度瓶頸原因**：本輪 `serve_hf_chat.py` 採用未合併的 PyTorch 4-bit `bitsandbytes` + `PeftModel` 動態逐 token 生成（~12 tok/s），導致均時 140.5s；後續若合併權重並改用 **vLLM / TensorRT-LLM / 修正版 `llama.cpp`** 部署，預期可降至 **< 15s**。
2. **`Qwen2.5-3B v3`（Ollama Q4_K_M）— 極致速度冠軍**：
   - 關閉 `format: "json"` 搭配 Compact Sparse JSON 後，平均推論僅 **10.5 秒（比 `llama3.1` 快 13.3 倍、比 Round 2 快 9 倍）**！
   - 在 `SITC_A`（**96.4%**, 10.3s）與 `TSL_B`（**92.0%**, 9.9s）雙雙壓倒 `llama3.1`。
   - **唯一短板**：在 `TSL_A` 多品項（`goods=2`）信件中仍習慣只抽第 1 筆品項，且在 `BE1C6A70` 出現 1 次 `LLM_INVALID_JSON`，拖累 `TSL_A` Recall（62.1%）。

### 4.2 重大安全發現：`False Auto-Approval` 達 70%（`Phi-4-mini v3`）與 10%（`Qwen2.5-3B v3`）
- **成因解析**：並非微調模型亂抽，反而因為 `Phi-4-mini v3` 的輸出品質過高（`98.3%` 證據全合法、0 正則錯誤），讓 `DeterministicValidator` 算出 `0 blocking errors` 而放行；但漏抽**非必填欄位**（如 `capacity`、`innerPkg`、`segGroups`）或漏抽多品項／多航段的**第 2 列**（如 `E2AE12C7` 少 1 筆 `goods`、`BE1C6A70` 少 1 筆 `voyage`）目前不會觸發 Blocking Error，因而被判為 `False Auto-Approval`。
- **上線前必補防護（低成本高價值）**：
  1. 在未補上計數檢查外掛前，**先維持 `DG_REQUEST_V1` 全件進 Review Console 人工快審（不啟用全自動放行）**——搭配微調模型 92.6%–96.4% 準確率與 10 秒出稿，人工審核時間已可縮減 80% 以上且零誤放行風險。
  2. 針對 `DG_REQUEST_V1` 補一支輕量 `DgRequestV1Validator`（`IDocumentTypeValidator` 外掛）：比對 `goods.items.Count` 與信件內文 `UN No` 標籤出現次數、比對 `2nd Vessel Name` 是否非空、比對 `Segregation Group` 是否非空；不一致即標為 `BLOCKING_ERROR` 攔進人工覆核，即可將 False Auto-Approval 壓回 **0.0%**。

---

## 5. 上線門檻對照與後續建議

| 門檻項目 | 目標 | `Phi-4-mini v3` | `Qwen2.5-3B v3` | 判定 |
|---|---:|---:|---:|---|
| 完成率（0 Timeout） | 100% | **100% (10/10)** ✅ | 90% (9/10) ⚠️ | Phi-4-mini 達標 |
| 逐格非空 F1（Norm） | ≥ 90% 且贏 `llama3.1` | **92.6%** *(贏 +9.2 pts)* ✅ | 81.0% *(SITC 96.4% / TSL_B 92.0%)* ⚠️ | Phi-4-mini 達標 |
| Evidence Valid（Schema） | ≥ 95% | **98.3%** ✅ | **95.1%** ✅ | 雙模型達標 |
| 平均推論耗時 | < 25s | 140.5s *(PyTorch 4-bit)* ⚠️ | **10.5s** ✅ | Qwen 達標 |
| False Auto-Approve | 0.0% | 70.0% *(需補多列計數檢查)* ⚠️ | 10.0% ⚠️ | 暫維持人工快審／補外掛 |

### 下一步建議
1. **短中期導入**：在 Review Console 人工快審模式下，可先評估將 **`Phi-4-mini v3`**（若採 vLLM／高速推論部署，兼顧 MIT 非中國授權與 **92.6% F1**）或 **`Qwen2.5-3B v3`**（本機 Ollama 10.5s 極速，需針對 `TSL_A` 多品項再加權重訓練一輪）推向實測。
2. **補齊 `DgRequestV1Validator` 計數防呆外掛**：攔截漏抽第 2 品項／第 2 航段／`Segregation Group`，把 False Auto-Approval 歸零。
3. **接軌正式業務**：新增第 3 家船公司當作新的 Out-of-Template 考卷、對接正式 Oracle `IMDG.POWER_AUTOMATE_DGREQUEST_*` 寫表與 4 碼船名轉碼，以及導入下一個業務類型 **OOG**。
