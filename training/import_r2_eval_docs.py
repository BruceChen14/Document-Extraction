"""
Import Round 6 evaluation sets (R2 New-Template Val + Locked Unseen ZIM) into the local SQLite DB
via the live C# API so both `run_benchmark.py` and the Angular Model Compare UI can evaluate & display
them with full RPA_FLAG_A ground truth.
"""
from __future__ import annotations

import json
import mimetypes
import sqlite3
import urllib.request
import uuid
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
R6_DIR = REPO_ROOT / "training" / "reports" / "splits_dg_request_v1_r6_multi_template"
DB_PATH = REPO_ROOT / "backend" / "src" / "DocExtraction.Api" / "data" / "doc_engine.db"
API_URL = "http://127.0.0.1:5106"


def build_multipart_upload(file_path: Path, target_schema: str = "DG_REQUEST_V1", schema_version: str = "1.0") -> tuple[bytes, str]:
    boundary = f"----DocExtractBoundary{uuid.uuid4().hex}"
    crlf = b"\r\n"
    parts: list[bytes] = []
    for name, val in [("TargetSchema", target_schema), ("SchemaVersion", schema_version)]:
        parts.append(
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="{name}"\r\n\r\n'
            f"{val}\r\n".encode("utf-8")
        )
    mime_type = mimetypes.guess_type(file_path.name)[0] or "application/octet-stream"
    parts.append(
        f"--{boundary}\r\n"
        f'Content-Disposition: form-data; name="File"; filename="{file_path.name}"\r\n'
        f"Content-Type: {mime_type}\r\n\r\n".encode("utf-8")
        + file_path.read_bytes()
        + crlf
    )
    parts.append(f"--{boundary}--\r\n".encode("utf-8"))
    return b"".join(parts), f"multipart/form-data; boundary={boundary}"


def http_json(url: str, method: str = "GET", body: bytes | None = None, headers: dict[str, str] | None = None, timeout: int = 120) -> dict[str, Any]:
    req = urllib.request.Request(url, data=body, headers=headers or {}, method=method)
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        text = resp.read().decode("utf-8")
        return json.loads(text) if text.strip() else {}


def import_eval_jsonl(src_jsonl: Path, out_in_db_jsonl: Path, limit: int = 0) -> int:
    rows = [json.loads(l) for l in src_jsonl.read_text(encoding="utf-8").splitlines() if l.strip()]
    if limit > 0:
        rows = rows[:limit]

    conn = sqlite3.connect(str(DB_PATH), timeout=30)
    existing_by_fn = {
        fn: did
        for did, fn in conn.execute("SELECT doc_id, original_filename FROM documents WHERE target_schema='DG_REQUEST_V1'").fetchall()
    }
    conn.close()

    out_rows: list[dict[str, Any]] = []
    imported_new = 0

    for rec in rows:
        fn = rec["source_filename"]
        tpl = rec["template_group"]
        src_dir = REPO_ROOT / rec.get("source_dir", "DG testing/second round")
        file_path = src_dir / fn
        if not file_path.exists():
            print(f"  [SKIP] Missing file: {file_path}", flush=True)
            continue

        doc_id = existing_by_fn.get(fn)
        if not doc_id:
            payload, content_type = build_multipart_upload(file_path)
            up = http_json(f"{API_URL}/api/documents/upload", method="POST", body=payload, headers={"Content-Type": content_type})
            doc_id = up.get("docId") or up.get("DocId")
            if not doc_id:
                raise RuntimeError(f"Upload failed for {fn}: {up}")

            http_json(
                f"{API_URL}/api/documents/{doc_id}/template-group",
                method="PATCH",
                body=json.dumps({"templateGroup": tpl}).encode("utf-8"),
                headers={"Content-Type": "application/json"},
            )
            http_json(f"{API_URL}/api/documents/{doc_id}/parse", method="POST", body=b"")
            existing_by_fn[fn] = doc_id
            imported_new += 1

        # Store full GT in verified_extraction_json so Compare UI & benchmarks have exact GT
        gt_json_str = rec["messages"][-1]["content"]
        conn = sqlite3.connect(str(DB_PATH), timeout=30)
        try:
            conn.execute(
                """
                UPDATE documents
                SET template_group = ?,
                    verified_extraction_json = ?,
                    final_json = COALESCE(final_json, ?),
                    status = CASE WHEN status IN ('RECEIVED', 'PARSED') THEN 'DISPATCHED' ELSE status END
                WHERE doc_id = ?
                """,
                (tpl, gt_json_str, gt_json_str, doc_id),
            )
            conn.commit()
        finally:
            conn.close()

        eval_rec = dict(rec)
        eval_rec["r6_ref_id"] = rec["sample_id"]
        eval_rec["sample_id"] = doc_id
        out_rows.append(eval_rec)

    with out_in_db_jsonl.open("w", encoding="utf-8") as f:
        for r in out_rows:
            f.write(json.dumps(r, ensure_ascii=False) + "\n")

    print(f"[OK] {src_jsonl.name} -> {len(out_rows)} docs in DB ({imported_new} newly uploaded) -> {out_in_db_jsonl.name}", flush=True)
    return len(out_rows)


def main() -> int:
    import_eval_jsonl(
        R6_DIR / "val_r2_new_templates_full_gt.jsonl",
        R6_DIR / "val_r2_new_templates_in_db_full_gt.jsonl",
    )
    # Import 15 representative ZIM locked unseen docs (includes all multi-goods & seggroup first)
    import_eval_jsonl(
        R6_DIR / "locked_unseen_zim_full_gt.jsonl",
        R6_DIR / "locked_unseen_zim_in_db_full_gt.jsonl",
        limit=15,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
