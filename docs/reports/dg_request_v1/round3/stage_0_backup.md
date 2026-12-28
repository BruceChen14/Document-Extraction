# Round 3 — Stage 0 報告：環境備份與 Round 2 基準鎖定

- **執行時間：** `2026-12-29`
- **分支：** `v2`
- **目標：** 在動任何程式碼、清洗 GT 或匯入新信件前，完整備份現有 SQLite 資料庫與 Round 2 考卷／報表快照，確保隨時可還原並支援跨輪縱向對比。

---

## 1. SQLite 資料庫線上熱備份（WAL 合併）

因 `doc_engine.db` 啟用 WAL 模式（原本含 `doc_engine.db-wal` 4.17 MB），本次使用 SQLite Online Backup API 產出單檔自包含備份，並執行 `PRAGMA integrity_check` 驗證。

| 項目 | 數值 |
|---|---|
| 本機備份路徑（git-ignored） | `backend/src/DocExtraction.Api/data/backups/pre_round3_20261229/doc_engine.db` |
| 備份大小 | `2,367,488 bytes` (~2.26 MB) |
| SHA-256（前 16 碼） | `1c07f0facf3bb617` |
| `PRAGMA integrity_check` | **`ok`** |
| 總文件數 | `42` |

### 資料庫現況盤點（備份當下）

| `target_schema` | `status` | 筆數 |
|---|---|---:|
| `DG_REQUEST_V1` | `DISPATCHED`（含人工核准 GT） | 33 |
| `DG_REQUEST_V1` | `PROCESSING_FAILED` | 2 |
| `DG_REQUEST_V1` | `REJECTED` | 3 |
| `SI_V1` | `DISPATCHED` | 1 |
| `SI_V1` | `HUMAN_APPROVED` | 1 |
| `SI_V1` | `PENDING_REVIEW` | 2 |

**既有 `DG_REQUEST_V1` 黃金資料分佈（`verified_extraction_json` 非空，共 33 封）：**
- `SITC_TEMPLATE_A`：12 封
- `TSL_TEMPLATE_A`：14 封
- `TSL_TEMPLATE_B`：7 封

---

## 2. Round 2 考卷與報表快照鎖定

已將 Round 2 原始切分集與評測 JSON/MD 完整複製至本機快照目錄 `training/reports/snapshots_r2_20261229/`（已加入 `.gitignore` 保護，不推上 GitHub）：

| 快照檔案 | 大小 (bytes) | SHA-256（前 16 碼） |
|---|---:|---|
| `dg_request_v1_all.jsonl` | 464,226 | `4146e5579ddd94df` |
| `splits_dg_request_v1/train.jsonl` | 212,322 | `cdf43455b4c913c5` |
| `splits_dg_request_v1/val.jsonl` | 41,468 | `4513cc16722d9105` |
| `splits_dg_request_v1/locked_test.jsonl` | 85,564 | `8be9a623f5a6e224` |
| `splits_dg_request_v1/split_report.json` | 336 | `c1288455a76e1db6` |
| `dg_request_v1_val_v2.json` | 163,429 | `2781600d0de4eaaa` |
| `dg_request_v1_val_v2.md` | 702 | `c366b1b0f9488d16` |
| `dg_request_v1_locked_v2.json` | 249,864 | `c316b1e6d7f0816f` |
| `dg_request_v1_locked_v2.md` | 696 | `282aef1f1b668dbb` |

---

## 3. 安全與 Git 狀態確認
- 已更新 `.gitignore` 補強忽略規則：`training/reports/snapshots_*/`、`training/reports/*_v3*.json`、`training/reports/*_recomputed*.json`。
- 確認未外洩任何船公司 Email 原文、SQLite DB 或逐筆明文報表至 GitHub。

## 下一步
- 進入 **Stage 1**：修正 `run_benchmark.py`（並重算 Round 2 真實基準線）、修正 `export_dataset.py`、強化 C# 推論／驗證器、建立 `Phi-4-mini` 本機 PyTorch 推論服務、以及於 `train_qlora.py` 加入 30 分鐘自動存檔與斷點續訓。
