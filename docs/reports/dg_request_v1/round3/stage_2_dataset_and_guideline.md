# Round 3 — Stage 2 報告：標註準則統一與黃金資料擴充（33 → 72 獨立案件）

- **執行日期：** `2026-12-29`
- **分支：** `v2`
- **目標：** 統一既有 33 封黃金資料的標註不一致、對 220 封 `.msg` 執行同案件（BookingRef）去重，並將 `TSL_TEMPLATE_A`、`SITC_TEMPLATE_A`、`TSL_TEMPLATE_B` 三種版型擴充至 **72 封獨立黃金案件**（均通過 C# `DeterministicValidator` 零 Blocking Error 檢核核准），建立零洩漏分層切分集。

---

## 1. 標註準則定案與既有 33 封清洗統計

### 1.1 統一標註規範（DG_REQUEST_V1）
1. **`reqNo`**：
   - `TSL_TEMPLATE_A`：固定取信內 `Request Number : <val>`（如 `"1"`），不再誤將 `01: Booking No` 重複抄入 `reqNo`。
   - `SITC_TEMPLATE_A`：信內 `Shipper ref no. (S/O)` 有值時填入，空白則 `NOT_FOUND`。
   - `TSL_TEMPLATE_B`：無表頭級 Request No 時維持 `NOT_FOUND`。
2. **`containerType`**：配合 `spec.json` 二碼正規表達式 `^[A-Za-z]{2}$`，`ISO TANK` / `TANK` 統一標註為 `TK`（錨定於正確的 `Container : ...` 區塊）。
3. **`outerPkgType`**：純包裝類型（不含數量前綴，如 `203 x Unpackaged` 統一為 `Unpackaged`）。
4. **`packingGroup` / `limitedQty` / `exceptedQty`**：完整擷取 `24: Packing Group / Packing Code` 前半段之 `I`/`II`/`III`；清除 `19: Limited Quantity/Excepted Quantity : 0/` 殘留的 `"0"` / `"0/"` / `"/"` 無效雜訊。
5. **`addInfo` / `otherDetails` / `goodsAddInfo`**：`addInfo` 僅放緊急聯絡人（不放寄件簽名檔），`otherDetails` 不塞入 EMS，EMS 統一歸入 `goodsAddInfo`。
6. **UI 雜訊清零**：所有 `"origin": "MANUAL"` 鍵於匯出階段遞迴移除，確保訓練目標 JSON 100% 符合標準 Schema。

### 1.2 既有 33 封清洗修正統計

| 修正項目 | 修正筆數 |
|---|---:|
| 移除 UI `"origin"` 鍵 | 27 |
| 修正 `TSL_TEMPLATE_A` `reqNo`（Booking No → `Request Number`） | 11 |
| 正規化 `TSL_TEMPLATE_B` 港口／航次括號格式（與其餘 `TSL_B` 一致） | 8 |
| 補回 `TSL_TEMPLATE_A` 漏標之 `packingGroup` | 7 |
| 清除 `limitedQty` / `exceptedQty` `"0"` / `"0/"` 雜訊 | 6 |
| 補齊 `SITC_TEMPLATE_A` `Shipper ref no. (S/O)` 至 `reqNo` | 5 |
| 修正 `otherDetails` EMS 誤填、`pol` 拼字（`CXMN`→`CNXMN`）、`TKS` 錯誤證據、簽名檔誤填 `addInfo`、`outerPkgType` 數量前綴 | 各 1 |

---

## 2. 去重擴充與分層切分結果（Train 57 / Val 15）

從 `DG testing/mail/` 220 封 `.msg` 依 `(template_group, BookingRef)` 去重（排除重複的 `RE_`/`FW_`/`(1)` 副本），並優先納入多品項（`goods >= 2`）與多航段（`voyages >= 2`）高難度案件，經本機後端 API 解析、C# `DeterministicValidator` 零 Blocking Error 檢核與 `/api/reviews/{docId}/approve` 正式核准入庫（共新增 **42 封** 獨立黃金案件；連同原 33 封去重 3 筆重複案件後，合計 **72 封獨立案件**）。

| 版型 (`template_group`) | 獨立黃金案件 | Train | Val | 同案件洩漏 (`case_leakage_detected`) |
|---|---:|---:|---:|---|
| `TSL_TEMPLATE_A` | 31 | 25 | 6 | `false` |
| `SITC_TEMPLATE_A` | 28 | 22 | 6 | `false` |
| `TSL_TEMPLATE_B` | 13 | 10 | 3 | `false` |
| **合計** | **72** | **57** | **15** | **`false`（零洩漏）** |

### 資料品質與複雜度稽核（`dg_request_v1_r3_full.jsonl`）

| 稽核指標 | 數值 |
|---|---:|
| 去重後獨立案件數 | **72**（自動剔除 3 筆重複 BookingRef） |
| 殘留 UI `"origin"` 鍵筆數 | **0 / 72** |
| 多品項案件（`goods >= 2`） | **27 封**（大幅補強 Round 2 漏抽第 2 品項弱點） |
| 多航段案件（`voyages >= 2`） | **21 封**（大幅補強 Round 2 漏抽第 2 航段弱點） |
| 含隔離群組案件（`segGroups >= 1`） | **2 封** |
| Full JSON 平均／最大 `assistant` 長度 | 平均 `8,553` chars / 最大 **`22,741` chars** |

> **關鍵發現（呼應 Stage 3 必要性）**：納入 4–6 品項長信件後，Full JSON 輸出最長達 `22,741` 字元（~6,500 tokens），會超過 `cutoff_len=4096` 導致截斷。下一階段 **Stage 3（Sparse JSON）** 省略空欄位後將大幅縮短輸出長度，徹底解決長案件截斷與漏括號問題。

---

## 3. 新增工具檔案
- `training/stage2_template_parser.py`：3 種船公司模板的純原文證據錨定解析器（確保每個值均精準綁定 `E_BODY_Bxxx`）。
- `training/stage2_run_pipeline.py`：Stage 2 自動化清洗、C# `DerivedTextBuilder` 字元級一致性驗證與即時 API 核准管線。

## 下一步
- 立即進入 **Stage 3**：於 C# 後端與匯出器完整打通 **Sparse JSON 輸出協議**（`outputFormat: "sparse"`、`MODE=EVIDENCE_STRICT_SPARSE`、後端自動補齊 `NOT_FOUND` 還原為標準 Schema JSON），並實測輸出 Token 縮減幅度與回歸測試。
