# Round 3 — Stage 4 報告：雙模型同條件 QLoRA 訓練收斂結果（RTX 5060 8GB）

- **執行日期：** `2026-12-29`
- **分支：** `v2`
- **硬體環境：** Windows 11、NVIDIA GeForce RTX 5060 (8 GB VRAM, `sm_120`)、16 GB RAM
- **資料集：** `training/reports/splits_dg_request_v1_r3_sparse/`（Compact Sparse JSON、0 `"origin"` 雜訊、涵蓋 `TSL_TEMPLATE_A` + `SITC_TEMPLATE_A` + `TSL_TEMPLATE_B` 三種版型、同案件零洩漏）

---

## 1. 雙模型訓練設定與收斂總覽（Round 2 → Round 3 對照）

兩組模型皆採用 **4-bit NF4 QLoRA（`r=16`, `alpha=32`, `all-linear`）**、**Assistant-Only Completion Loss**、**`skip_truncated=true`（100% 零截斷）**、**每 30 分鐘自動存 Checkpoint（`save_every_minutes=30`）** 與 **`best_adapter` 獨立備份**。

| 項目 | 候選 A：`Qwen2.5-3B v3` | 候選 B：`Phi-4-mini v3` |
|---|---|---|
| Base Model | `Qwen/Qwen2.5-3B-Instruct` (3.0B / Apache 2.0) | `microsoft/Phi-4-mini-instruct` (3.8B / MIT 非中國) |
| 輸出協議 | Compact Sparse JSON (`MODE=EVIDENCE_STRICT_SPARSE`) | Compact Sparse JSON (`MODE=EVIDENCE_STRICT_SPARSE`) |
| `cutoff_len` / 零截斷有效樣本 | `4096` / Train **40**、Val **10**（`truncated=0`） | `3840` / Train **42**、Val **10**（`truncated=0`） |
| Epochs / Steps | 7 Epochs（70 steps） | 7 Epochs（77 steps） |
| 總訓練耗時 | **21m 14s**（`1,273.5s`） | **39m 20s**（`2,360.2s`） |
| 平均 `train_loss` | `0.03359` | `0.05052` |
| Epoch 1 `eval_loss` | `0.04993` *(Round 2 為 `0.1673`)* | `0.08985` *(Round 2 為 `0.2560`)* |
| **最佳 `eval_loss`（Epoch）** | **`0.01116`（Epoch 5 / step 50）** *(Round 2 為 `0.0125`)* | **`0.01585`（Epoch 4 / step 44）** *(Round 2 為 `0.0186`)* |
| 推論部署形式 | FP16 合併並匯入 Ollama `dg-request-qwen25-3b:v3` (`Q4_K_M`, `format=null`) | 本機 PyTorch/Transformers 服務（`serve_hf_chat.py`, 4-bit NF4 + `final_adapter`, `:11435`） |
| Checkpoint 保護產物 | `best_adapter`, `final_adapter`, `checkpoint-40/50/60/70`, `merged_fp16` | `best_adapter`, `final_adapter`, `checkpoint-44/55/66/77` |

---

## 2. 逐 Epoch `eval_loss` 收斂曲線

| Epoch | `Qwen2.5-3B v3` `eval_loss` | `Phi-4-mini v3` `eval_loss` |
|---:|---:|---:|
| 1 | `0.04993` | `0.08985` |
| 2 | `0.01846` | `0.02068` |
| 3 | `0.01360` | `0.01753` |
| 4 | `0.01211` | **`0.01585`** *(Best — `load_best_model_at_end` 選用)* |
| 5 | **`0.01116`** *(Best — `load_best_model_at_end` 選用)* | `0.01627` |
| 6 | `0.01123` | `0.01632` |
| 7 | `0.01117` | `0.01638` |

### 訓練觀察
1. **Sparse JSON ＋ 乾淨資料加速收斂 3 倍**：Epoch 1 的 `eval_loss` 在兩個模型上都比 Round 2 降低約 **3 倍**（Qwen `0.167 → 0.050`、Phi-4-mini `0.256 → 0.090`），且在涵蓋 3 種版型、資料量放大 2 倍後，最佳 `eval_loss` 反而雙雙創新低。
2. **無過擬合漂移**：兩組都在 Epoch 4–5 達最佳點，`load_best_model_at_end=true` 自動載回最佳權重存成 `final_adapter` 並備份於 `best_adapter/`。

---

## 3. 新增訓練設定檔
- `training/configs/qlora_dg_request_rtx5060_qwen3b_v3.yaml`
- `training/configs/qlora_dg_request_rtx5060_phi4mini_v3.yaml`
- `training/modelfiles/dg_request_qwen25_3b_v3.Modelfile`

## 下一步
- 立即進入 **Stage 5（最終 PK 驗收）**：啟動 `serve_hf_chat.py` 掛載 `Phi-4-mini v3`，使用升級版 `run_benchmark.py`（啟用 8GB VRAM 顯存自動切換）在 **Round 3 Seen-Template Val** 與 **Round 2 舊考卷（縱向對比）** 上，同場評測 `Qwen2.5-3B v3`、`Phi-4-mini v3` 與 `llama3.1` 1-shot！
