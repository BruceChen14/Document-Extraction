# Round 3 — Stage 3 報告：Sparse JSON 輸出協議實作與 Token 縮減實測

- **執行日期：** `2026-12-29`
- **分支：** `v2`
- **目標：** 解決 5 張表（特別是 `goods` 28 欄）輸出大量空 `NOT_FOUND` 物件造成 Token 膨脹、推論變慢與 3B 小模型易漏關括號的問題，實作端到端零破壞性的 **Compact Sparse JSON 協議**。

---

## 1. 端到端設計與零 Train-Serve Skew 隔離

1. **新舊模型版本隔離**：
   - `ModelProfile` 新增 `outputFormat: "full" | "sparse"`（舊模型預設 `"full"` 不受影響；Round 3 雙模型 `dg-request-v1-lora-qwen3b-v3` 與 `dg-request-v1-lora-phi4mini-v3` 設為 `"sparse"`）。
   - C# `PromptAssemblyService.BuildMinimalSystemHeader(...)` 與 Python `export_dataset.py` 共用一致標頭：
     - Full：`TASK=EXTRACT SCHEMA=DG_REQUEST_V1 VERSION=1.0 MODE=EVIDENCE_STRICT`
     - Sparse：`TASK=EXTRACT SCHEMA=DG_REQUEST_V1 VERSION=1.0 MODE=EVIDENCE_STRICT_SPARSE`
2. **Compact Sparse JSON 格式**：
   - 省略所有 `NOT_FOUND` 空欄位與空子表（如空 `segGroups`）。
   - 省略有值欄位上冗餘的 `"status":"PRESENT"` 與多餘空白（`separators=(",",":")`），每格僅輸出 `{"rawValue":"...","evidence":[...]}`。
3. **後端無縫自動補齊還原（`SparseExtractionHydrator.cs`）**：
   - `DocumentExtractionService` 於收到 `outputFormat == "sparse"` 模型輸出後，自動依 `spec.json` 將所有缺席欄位補回標準 `NOT_FOUND` 物件，並為有值欄位補回 `"status": "PRESENT"`。
   - **安全不打折**：刻意保留模型幻覺產出的未知 Root／子表鍵，確保下游 `DeterministicValidator` 仍會將非法欄位攔為 `BLOCKING_ERROR`。
   - 下游 `DeterministicValidator`、Angular Review Console、Outbox DB Writer 與 `run_benchmark.py` 完全不需更動。

---

## 2. 實測數據：清理多層轉寄串信 ＋ Full vs Sparse Token 縮減對比

在進行實際 Tokenizer 長度稽核時，額外發現 Stage 2 首批匯入中有 **24 封**多層轉寄串信（信件內文包含 2–8 次重複 `Booking No` 導致容器／品項重複累加），本階段已全數汰除並替換為乾淨的單一表單獨立案件，最終鎖定 **65 封純淨獨立案件**（`TSL_A 28` + `SITC_A 24` + `TSL_B 13`，切分為 **Train 51 / Val 14**，零同案件洩漏）。

### Full JSON vs Compact Sparse JSON 實測縮減幅度（N = 65 獨立案件）

| 量測對象 | Full JSON | Compact Sparse JSON | 縮減幅度 / 改善 |
|---|---:|---:|---:|
| Assistant JSON 平均字元數 | 8,559 chars | **5,305 chars** | **-38.0%** |
| Assistant JSON 最大字元數 | 22,741 chars | **14,985 chars** | **-34.1%** |
| **`Qwen2.5-3B`** 平均輸出 Tokens | 3,174 tok | **1,963 tok** | **-38.1%** |
| **`Qwen2.5-3B`** 平均總 Tokens（`<= 4096` 筆數） | 4,782 tok (`41/65`) | **3,573 tok (`50/65`)** | **-25.3% / +9 封免截斷** |
| **`Phi-4-mini`** 平均輸出 Tokens | 2,968 tok | **1,770 tok** | **-40.4%** |
| **`Phi-4-mini`** 平均總 Tokens（`<= 4096` 筆數） | 4,314 tok (`41/65`) | **3,119 tok (`53/65`)** | **-27.7% / +12 封免截斷** |

> **零截斷防呆升級**：另於 `training/train_qlora.py` 新增 `skip_truncated: true` 選項，使極少數 4–6 品項超長案件（> 4096 tokens）在訓練階段乾淨略過，**保證 100% 訓練樣本都具備完整結尾 `}`**，杜絕模型學到半截 JSON。

---

## 3. 回歸測試驗證結果（全綠）

| 測試項目 | 結果 |
|---|---|
| Python 單元測試（`training/tests/test_flywheel_and_benchmark.py`） | **4 / 4 PASS** |
| C# 單元測試（`DocExtraction.Tests.Unit`，含新增 `SparseExtractionHydrator` 與 `MODE=EVIDENCE_STRICT_SPARSE` 測試） | **83 / 83 PASS** |
| C# Release API 編譯（`DocExtraction.Api`） | **Build Succeeded（0 Warnings, 0 Errors）** |

## 下一步
- 立即進入 **Stage 4**：於 RTX 5060（8 GB VRAM）上以同一份乾淨的 Sparse 切分集（`splits_dg_request_v1_r3_sparse/`）依序訓練 **Qwen2.5-3B v3** 與 **Phi-4-mini v3**（啟用每 30 分鐘自動存 Checkpoint 與 `best_adapter` 獨立備份）。
