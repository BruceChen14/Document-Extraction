"""Import benchmark PK JSON outputs into SQLite model_extraction_runs for side-by-side UI comparison."""
import argparse
import json
import pathlib
import sqlite3
from datetime import datetime, timezone


DDL = """
CREATE TABLE IF NOT EXISTS model_extraction_runs (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    doc_id TEXT NOT NULL,
    target_schema TEXT NOT NULL,
    model_profile_id TEXT NOT NULL,
    model_name TEXT NULL,
    inference_mode TEXT NULL,
    draft_json TEXT NULL,
    validation_issues_json TEXT NULL,
    duration_ms INTEGER NOT NULL DEFAULT 0,
    prompt_tokens INTEGER NULL,
    completion_tokens INTEGER NULL,
    leaf_norm_f1 REAL NULL,
    blocking_error_count INTEGER NOT NULL DEFAULT 0,
    warning_count INTEGER NOT NULL DEFAULT 0,
    success INTEGER NOT NULL DEFAULT 1,
    error_code TEXT NULL,
    source_tag TEXT NULL,
    created_at TEXT NOT NULL,
    UNIQUE(doc_id, model_profile_id)
);
CREATE INDEX IF NOT EXISTS ix_model_extraction_runs_doc_id ON model_extraction_runs(doc_id);
"""


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument(
        "--report",
        default=r"d:\Document Extraction\training\reports\dg_request_v1_r3_val_pk.json",
    )
    parser.add_argument(
        "--db",
        default=r"d:\Document Extraction\backend\src\DocExtraction.Api\data\doc_engine.db",
    )
    parser.add_argument("--source-tag", default="round3_val_pk")
    args = parser.parse_args()

    report_path = pathlib.Path(args.report)
    data = json.loads(report_path.read_text(encoding="utf-8"))
    generated_at = data.get("generated_at_utc") or datetime.now(timezone.utc).isoformat()
    details = data.get("sample_details") or []

    conn = sqlite3.connect(args.db, timeout=30)
    try:
        conn.executescript(DDL)
        cur = conn.cursor()
        count = 0
        for item in details:
            doc_id = item.get("sample_id")
            profile_id = item.get("profile_id")
            if not doc_id or not profile_id:
                continue

            draft_obj = item.get("predicted_draft_json")
            if isinstance(draft_obj, (dict, list)):
                draft_str = json.dumps(draft_obj, ensure_ascii=False)
            elif isinstance(draft_obj, str):
                draft_str = draft_obj
            else:
                draft_str = None

            cur.execute(
                """
                INSERT INTO model_extraction_runs (
                    doc_id, target_schema, model_profile_id, model_name, inference_mode,
                    draft_json, validation_issues_json, duration_ms, prompt_tokens, completion_tokens,
                    leaf_norm_f1, blocking_error_count, warning_count, success, error_code, source_tag, created_at
                ) VALUES (?, ?, ?, ?, ?, ?, NULL, ?, ?, ?, ?, ?, 0, ?, ?, ?, ?)
                ON CONFLICT(doc_id, model_profile_id) DO UPDATE SET
                    target_schema = excluded.target_schema,
                    model_name = excluded.model_name,
                    inference_mode = excluded.inference_mode,
                    draft_json = excluded.draft_json,
                    duration_ms = excluded.duration_ms,
                    prompt_tokens = excluded.prompt_tokens,
                    completion_tokens = excluded.completion_tokens,
                    leaf_norm_f1 = excluded.leaf_norm_f1,
                    blocking_error_count = excluded.blocking_error_count,
                    success = excluded.success,
                    error_code = excluded.error_code,
                    source_tag = excluded.source_tag,
                    created_at = excluded.created_at;
                """,
                (
                    doc_id,
                    item.get("target_schema") or "DG_REQUEST_V1",
                    profile_id,
                    item.get("model_name"),
                    item.get("inference_mode"),
                    draft_str,
                    int(item.get("duration_ms") or 0),
                    item.get("prompt_tokens"),
                    item.get("completion_tokens"),
                    item.get("leaf_norm_f1"),
                    int(item.get("blocking_issue_count") or 0),
                    1 if item.get("completed") else 0,
                    item.get("error_code"),
                    args.source_tag,
                    generated_at,
                ),
            )
            count += 1
        conn.commit()
        print(f"Imported {count} model runs from {report_path.name} into model_extraction_runs.")
    finally:
        conn.close()


if __name__ == "__main__":
    main()
