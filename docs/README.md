# 文件總索引（`docs/`）

本目錄依文件性質分為四大類，所有訓練與評測階段報告集中於 `reports/<schema>/<round>/`：

## 1. 系統與研究規格（`specs/`）
- [V1 詳細實作規格](./specs/Document_Extraction_V1_Implementation_Spec.md)
- [Domain-native AI Core 規格書](./specs/Domain_Native_AI_Core_Spec.md)
- [文件擷取系統 V2 規格書（DDL 導入與隔離架構）](./specs/Document_Extraction_V2_Spec.md)
- [領域模型特化研究規格書（Benchmark / QLoRA）](./specs/Domain_Model_Research_Spec.md)
- [模型擷取結果檢視介面規格與部署手冊（Table-Driven UI + GitHub Pages）](./specs/Model_Extraction_Results_UI_Spec.md)

## 2. 開發與訓練計畫（`plans/`）
- [V1 實作開發計畫](./plans/IMPLEMENTATION_PLAN.md)
- [V2 分階段實作開發計畫](./plans/V2_IMPLEMENTATION_PLAN.md)
- [V2-6 Round 3 雙模型 QLoRA 訓練計畫](./plans/V2_6_ROUND3_TRAINING_PLAN.md)

## 3. 環境盤點與維運手冊（`ops/`）
- [專案現況盤點報告](./ops/PROJECT_DISCOVERY.md)
- [本機開發環境盤點](./ops/ENVIRONMENT.md)
- [部署與維運操作手冊](./ops/DEPLOYMENT_AND_OPERATIONS.md)
- [待業務與技術確認清單](./ops/OPEN_QUESTIONS.md)

## 4. 訓練與測試報告（`reports/`）
- **`reports/dg_request_v1/`**
  - [Round 1–2 QLoRA 實驗紀錄](./reports/dg_request_v1/round1_2_experiment_log.md)
  - **`round3/`**：Round 3 驗證、三模型 PK 與加速優化報告
    - [Stage 5：三模型同場 PK 成績單](./reports/dg_request_v1/round3/stage_5_benchmark_pk.md)
    - [Stage 6：Phi-4-mini v3 推論 8.2× 加速與 QLoRA Merge Drift 根因根治](./reports/dg_request_v1/round3/stage_6_phi4_acceleration.md)
