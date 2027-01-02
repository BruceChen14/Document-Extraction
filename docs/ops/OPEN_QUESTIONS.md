# 待業務與技術確認事項清單 (OPEN_QUESTIONS.md)

> **專案版本：** V1.0  
> **建立時間：** 2026-11-18  
> **依據規範：** `docs/specs/Document_Extraction_V1_Implementation_Spec.md` 第 20 節

在進入相關實作階段前，下列問題需由專案負責人或業務端逐步確認，實作人員不得任意推定或硬編碼：

---

## 1. 欄位定義與業務規則 (影響 Phase 3、Phase 4)

1. **`SI_V1` 核心必填欄位清單**：
   - 初始規格建議 BookingNo、Shipper、Containers 為必要（Required）；Consignee、PortOfLoading、PortOfDischarge 是否亦為強制必填？
   - `notifyParty` 於一般情況下是否允許為 `NOT_FOUND`（選填）？
2. **多角色實體識別優先順序**：
   - 文件中若同時出現 Shipper、Booking Party、Forwarding Agent、Consignee，當標籤不明確時的業務辨識原則為何？
3. **重量規則與加總**：
   - `TotalGrossWeight` 是否必須完全等於各 Container 之 `grossWeight` 總和？（實務上常有提單總重含包裝、托盤或磅差，是否初期先作為 Warning 而非 Blocking Error？）
4. **裝卸港邏輯**：
   - 是否存在任何業務特例允許裝貨港（POL）與卸貨港（POD）相同？（若無，可於 Phase 4 納入跨欄位檢核）。

---

## 2. 主檔與代碼映射 (影響 Phase 4)

5. **UN/LOCODE 港口代碼主檔**：
   - 初期是否由專案提供基礎 `ports.json`（例如常見基本港 KAOHSIUNG -> TWKHH, LOS ANGELES -> USLAX）作為對照依據？後續更新機制為何？
6. **貨櫃型號 (ISO Container Type) 對照主檔**：
   - 如文件出現 `40HQ`、`40'HC`、`40HIGH CUBE`，標準 ISO 6346 應映射為 `45G1` 或業務內部慣用代碼？是否提供初始 `container_types.json`？

---

## 3. 人工覆核與放行策略 (影響 Phase 4、Phase 5)

7. **Warning 核准權限**：
   - 哪些 Warning 類型的異常允許覆核人員手動勾選並加註理由後予以核准放行？
8. **覆核人員身分識別**：
   - V1 初始階段若未建置專屬認證登入系統，`review_audit` 的 `reviewer` 欄位是否先由前端送入操作員自訂代號或系統預設值（例如 `reviewer_admin`）？

---

## 4. 下游整合與輸出 (影響 Phase 6)

9. **輸出目標系統**：
   - V1 階段是否確認以 `FileOutputAdapter`（輸出標準 JSON 檔案至 `./data/exports/`）作為端到端閉環之驗收標準？是否已有現成 ERP/EDI API 端點需於 V1 銜接？
10. **資料留存與合規**：
    - 原始文件、`DocumentRepresentation`、`draft_json`、`final_json` 的歷史保留天數與清理策略為何？

---

## 5. 測試樣本 (影響 Phase 2、Phase 3)

11. **測試樣張提供**：
    - 是否有去識別化或已脫敏的代表性 PDF（原生與掃描件）及 EML 郵件檔可加入 `/tests/fixtures` 作為基準測試集？（若尚無，開發團隊將先建立合成擬真樣張）。
