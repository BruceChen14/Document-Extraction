import json
import sqlite3
import sys
import tempfile
import unittest
from pathlib import Path

TRAINING_ROOT = Path(__file__).resolve().parents[1]
if str(TRAINING_ROOT) not in sys.path:
    sys.path.insert(0, str(TRAINING_ROOT))

from export_dataset import (
    build_minimal_system_header,
    export_from_sqlite,
    grouped_split,
    write_jsonl,
)
from run_benchmark import (
    evaluate_benchmark,
    render_markdown_report,
    wilson_ci,
)


class TestFlywheelAndBenchmark(unittest.TestCase):
    def test_minimal_system_header_exact_parity_with_csharp(self):
        self.assertEqual(
            build_minimal_system_header("shipping.document.extract", "DG_BOOKING_V1", "1.0"),
            "TASK=EXTRACT SCHEMA=DG_BOOKING_V1 VERSION=1.0 MODE=EVIDENCE_STRICT",
        )
        self.assertEqual(
            build_minimal_system_header("shipping.document.classify", "si_v1", "1.0"),
            "TASK=CLASSIFY SCHEMA=SI_V1 VERSION=1.0 MODE=EVIDENCE_STRICT",
        )

    def test_sqlite_export_grouped_split_and_benchmark_harness_across_three_schemas(self):
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            db_path = tmp_path / "doc_engine.db"
            derived_dir = tmp_path / "derived"
            derived_dir.mkdir(parents=True, exist_ok=True)

            conn = sqlite3.connect(str(db_path))
            conn.executescript(
                """
                CREATE TABLE documents (
                    doc_id TEXT PRIMARY KEY,
                    target_schema TEXT NOT NULL,
                    schema_version TEXT NOT NULL,
                    source_type TEXT NOT NULL,
                    derived_text_path TEXT NULL,
                    verified_extraction_json TEXT NULL,
                    template_group TEXT NULL,
                    human_approved_at TEXT NULL,
                    created_at TEXT NOT NULL
                );
                CREATE TABLE review_audit (
                    audit_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    doc_id TEXT NOT NULL,
                    action TEXT NOT NULL,
                    field_path TEXT NULL
                );
                """
            )

            # Seed 5 template groups per schema across SI_V1, OOG_V1, DG_BOOKING_V1
            schemas = [
                ("SI_V1", "bookingNo", "YMLU"),
                ("OOG_V1", "bookingNo", "OOG"),
                ("DG_BOOKING_V1", "bookingNo", "DG"),
            ]
            idx = 1
            for schema_name, field_key, prefix in schemas:
                for grp_i in range(1, 6):
                    for copy_i in range(1, 3):
                        doc_id = f"DOC-{prefix}-{grp_i}-{copy_i}"
                        derived_rel = f"derived/{doc_id}.txt"
                        (tmp_path / derived_rel).write_text(
                            f"[TARGET:P1_B01] BOOKING NO: {prefix}-{grp_i}{copy_i}",
                            encoding="utf-8",
                        )
                        verified_json = json.dumps(
                            {
                                "schema": schema_name,
                                "schemaVersion": "1.0",
                                field_key: {
                                    "rawValue": f"{prefix}-{grp_i}{copy_i}",
                                    "status": "PRESENT",
                                    "evidence": [
                                        {"blockId": "P1_B01", "quote": f"BOOKING NO: {prefix}-{grp_i}{copy_i}"}
                                    ],
                                },
                            }
                        )
                        conn.execute(
                            """
                            INSERT INTO documents (
                                doc_id, target_schema, schema_version, source_type,
                                derived_text_path, verified_extraction_json, template_group,
                                human_approved_at, created_at
                            ) VALUES (?, ?, '1.0', 'PDF_NATIVE', ?, ?, ?, ?, ?)
                            """,
                            (
                                doc_id,
                                schema_name,
                                derived_rel,
                                verified_json,
                                f"CARRIER_{grp_i}_{schema_name}",
                                "2026-12-22T00:00:00Z" if copy_i == 2 else None,
                                f"2026-12-22T00:00:{idx:02d}Z",
                            ),
                        )
                        if copy_i == 2:
                            conn.execute(
                                "INSERT INTO review_audit (doc_id, action, field_path) VALUES (?, 'FIELD_MODIFIED', ?)",
                                (doc_id, field_key),
                            )
                        idx += 1

            conn.commit()
            conn.close()

            # 1. Export all verified records from SQLite
            all_records = export_from_sqlite(db_path, tmp_path)
            self.assertEqual(len(all_records), 30)

            human_only = export_from_sqlite(db_path, tmp_path, only_human_corrected=True)
            self.assertEqual(len(human_only), 15)

            # 2. Grouped Split strictly by template_group -> ZERO leakage
            train_set, val_set, test_set, split_report = grouped_split(all_records)
            self.assertEqual(len(train_set) + len(val_set) + len(test_set), 30)
            self.assertGreater(len(train_set), 0)
            self.assertGreater(len(val_set), 0)
            self.assertGreater(len(test_set), 0)

            for schema_name, summary in split_report["by_schema"].items():
                self.assertFalse(summary["template_leakage_detected"])
                self.assertTrue(
                    set(summary["train_groups"]).isdisjoint(summary["val_groups"]),
                    f"Leakage between train & val for {schema_name}",
                )
                self.assertTrue(
                    set(summary["train_groups"]).isdisjoint(summary["locked_test_groups"]),
                    f"Leakage between train & test for {schema_name}",
                )
                self.assertTrue(
                    set(summary["val_groups"]).isdisjoint(summary["locked_test_groups"]),
                    f"Leakage between val & test for {schema_name}",
                )

            # 3. Run Benchmark Harness on locked_test across 2 profiles (prompt baseline vs finetuned)
            truth_by_id = {
                r["sample_id"]: r["messages"][2]["content"]
                for r in test_set
            }

            def mock_dry_run_executor(doc_id: str, schema: str, profile_id: str):
                truth = truth_by_id[doc_id]
                if profile_id == "shipping-doc-lora-v1":
                    # Finetuned profile gets 100% exact match with fewer prompt tokens & lower latency
                    return {
                        "success": True,
                        "inferenceMode": "finetuned",
                        "resolvedModelName": "shipping-doc-extractor:v1",
                        "durationMs": 450,
                        "promptTokens": 320,
                        "completionTokens": 110,
                        "outputJson": json.dumps(
                            {
                                "draftJson": truth,
                                "validation": {"isAutoApprovable": True, "issues": []},
                            }
                        ),
                    }
                else:
                    # Prompt baseline simulates 1 wrong value that slipped auto-approval to verify False Auto-Approval metric
                    pred_obj = json.loads(truth)
                    if schema == "DG_BOOKING_V1":
                        pred_obj["bookingNo"]["rawValue"] = "WRONG-VALUE"
                    return {
                        "success": True,
                        "inferenceMode": "prompt",
                        "resolvedModelName": "llama3.1:latest",
                        "durationMs": 1400,
                        "promptTokens": 1850,
                        "completionTokens": 120,
                        "outputJson": json.dumps(
                            {
                                "draftJson": json.dumps(pred_obj),
                                "validation": {"isAutoApprovable": True, "issues": []},
                            }
                        ),
                    }

            bench_report = evaluate_benchmark(
                samples=test_set,
                profiles=["extract-default-prompt", "shipping-doc-lora-v1"],
                executor=mock_dry_run_executor,
            )
            self.assertEqual(len(bench_report["results"]), 6)  # 3 schemas * 2 profiles

            dg_prompt = next(
                r for r in bench_report["results"]
                if r["target_schema"] == "DG_BOOKING_V1" and r["profile_id"] == "extract-default-prompt"
            )
            dg_lora = next(
                r for r in bench_report["results"]
                if r["target_schema"] == "DG_BOOKING_V1" and r["profile_id"] == "shipping-doc-lora-v1"
            )
            self.assertEqual(dg_prompt["doc_exact_match_rate"], 0.0)
            self.assertEqual(dg_prompt["false_auto_approval_rate"], 1.0)
            self.assertEqual(dg_lora["doc_exact_match_rate"], 1.0)
            self.assertEqual(dg_lora["false_auto_approval_rate"], 0.0)
            self.assertLess(dg_lora["avg_prompt_tokens"], dg_prompt["avg_prompt_tokens"])

            md = render_markdown_report(bench_report)
            self.assertIn("| Target Schema | Model Profile |", md)
            self.assertIn("`DG_BOOKING_V1`", md)
            self.assertIn("`shipping-doc-lora-v1`", md)

            lo, hi = wilson_ci(18, 20)
            self.assertTrue(0.65 < lo < 0.90 < hi <= 1.0)


if __name__ == "__main__":
    unittest.main()
