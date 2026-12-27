"""
Batch importer for DG Request .msg / .eml emails into Document Extraction Platform V2.

Features:
- Automatically detects `template_group` (TSL_TEMPLATE_A, TSL_TEMPLATE_B, SITC_TEMPLATE_A, etc.)
- Supports deterministic stratified sampling (`--limit-per-group N`) or full import (`--limit-per-group 0`)
- Uploads each email with `targetSchema=DG_REQUEST_V1` (which ignores attachments via `ingestEmailAttachments: false`)
- Tags `template_group` via PATCH /api/documents/{docId}/template-group
- Runs Parse (`POST /api/documents/{docId}/parse`) and optionally Extract (`--extract`)

Usage examples:
    # Dry-run scan to preview template groups and sampled files:
    python training/import_dg_emails.py --input-dir "D:/Document Extraction/DG testing/mail" --limit-per-group 30 --dry-run

    # Upload + tag template_group + parse (balanced ~75 docs for first labeling batch):
    python training/import_dg_emails.py --input-dir "D:/Document Extraction/DG testing/mail" --api-url http://127.0.0.1:5106 --limit-per-group 30

    # Upload + tag + parse + run initial LLM extraction (ready for Review UI):
    python training/import_dg_emails.py --input-dir "D:/Document Extraction/DG testing/mail" --api-url http://127.0.0.1:5106 --limit-per-group 30 --extract
"""
from __future__ import annotations

import argparse
import collections
import hashlib
import json
import mimetypes
import pathlib
import urllib.error
import urllib.request
import uuid
from typing import Any, Optional

import extract_msg


STATUS_ENUM_MAP = {
    0: "RECEIVED",
    1: "PARSING",
    2: "PARSED",
    3: "EXTRACTING",
    4: "EXTRACTED",
    5: "AUTO_APPROVED",
    6: "PENDING_REVIEW",
    7: "HUMAN_APPROVED",
    8: "DISPATCH_PENDING",
    9: "DISPATCHED",
    10: "PROCESSING_FAILED",
    11: "REJECTED",
    12: "SKIPPED",
}


def normalize_status(raw: Any) -> str:
    if isinstance(raw, int):
        return STATUS_ENUM_MAP.get(raw, str(raw))
    if isinstance(raw, str) and raw.isdigit():
        return STATUS_ENUM_MAP.get(int(raw), raw)
    return str(raw or "").strip().upper()


def inspect_email(file_path: pathlib.Path) -> tuple[str, int]:
    """Inspect .msg or .eml body text to assign a deterministic template_group and body char length."""
    body = ""
    if file_path.suffix.lower() == ".msg":
        msg = extract_msg.Message(str(file_path))
        try:
            body = (msg.body or "").strip()
        finally:
            msg.close()
    else:
        body = file_path.read_text(encoding="utf-8", errors="replace").strip()

    if "01:  Booking No" in body or "01: Booking No" in body or "15: UN No" in body:
        grp = "TSL_TEMPLATE_A"
    elif "1. Container Seq. No." in body or "5. DG Ref. No." in body:
        grp = "TSL_TEMPLATE_B"
    elif "1. Booking ref no." in body or "Booking ref no." in body or "Shipper ref no." in body:
        grp = "SITC_TEMPLATE_A"
    else:
        grp = "DG_OTHER_TEMPLATE"
    return grp, len(body)


def detect_template_group(file_path: pathlib.Path) -> str:
    return inspect_email(file_path)[0]


def build_multipart_upload(
    file_path: pathlib.Path,
    target_schema: str,
    schema_version: str,
) -> tuple[bytes, str]:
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
    file_bytes = file_path.read_bytes()
    parts.append(
        f"--{boundary}\r\n"
        f'Content-Disposition: form-data; name="File"; filename="{file_path.name}"\r\n'
        f"Content-Type: {mime_type}\r\n\r\n".encode("utf-8")
        + file_bytes
        + crlf
    )
    parts.append(f"--{boundary}--\r\n".encode("utf-8"))
    return b"".join(parts), f"multipart/form-data; boundary={boundary}"


def http_json(
    url: str,
    method: str = "GET",
    body: Optional[bytes] = None,
    headers: Optional[dict[str, str]] = None,
    timeout: int = 180,
) -> dict[str, Any]:
    req = urllib.request.Request(url, data=body, headers=headers or {}, method=method)
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        text = resp.read().decode("utf-8")
        return json.loads(text) if text.strip() else {}


def sample_files_by_group(
    input_dir: pathlib.Path,
    limit_per_group: int,
    seed: str,
    max_body_chars: int = 0,
) -> dict[str, list[pathlib.Path]]:
    files = sorted(
        f for f in input_dir.iterdir()
        if f.is_file() and f.suffix.lower() in {".msg", ".eml"}
    )
    grouped: dict[str, list[pathlib.Path]] = collections.defaultdict(list)
    for f in files:
        grp, body_len = inspect_email(f)
        if max_body_chars > 0 and body_len > max_body_chars:
            continue
        grouped[grp].append(f)

    selected: dict[str, list[pathlib.Path]] = {}
    for grp, items in sorted(grouped.items()):
        # Deterministic hash order so re-runs pick the exact same stratified subset
        ordered = sorted(
            items,
            key=lambda p: hashlib.sha256(f"{seed}:{grp}:{p.name}".encode("utf-8")).hexdigest(),
        )
        if limit_per_group > 0:
            selected[grp] = ordered[:limit_per_group]
        else:
            selected[grp] = ordered
    return selected


def main(argv: Optional[list[str]] = None) -> int:
    parser = argparse.ArgumentParser(description="Batch import DG emails (.msg/.eml) with auto template_group tagging")
    parser.add_argument("--input-dir", required=True, help="Directory containing .msg / .eml files")
    parser.add_argument("--api-url", default="http://127.0.0.1:5106", help="Backend API base URL")
    parser.add_argument("--target-schema", default="DG_REQUEST_V1", help="Target schema (default: DG_REQUEST_V1)")
    parser.add_argument("--schema-version", default="1.0", help="Schema version (default: 1.0)")
    parser.add_argument(
        "--limit-per-group",
        type=int,
        default=30,
        help="Max emails per template_group (0 = import all; default: 30 for balanced labeling batch)",
    )
    parser.add_argument(
        "--max-body-chars",
        type=int,
        default=0,
        help="Optional max email body character length filter (e.g. 4500 to prioritize 1-2 container emails first)",
    )
    parser.add_argument("--seed", default="dg-v1-batch", help="Deterministic sampling seed")
    parser.add_argument("--extract", action="store_true", help="Also run LLM extraction after parsing")
    parser.add_argument("--validate", action="store_true", help="Also run deterministic validation after extraction (routes into Review Queue / Outbox)")
    parser.add_argument("--model-profile", default=None, help="Optional Model Registry profile override for --extract")
    parser.add_argument("--dry-run", action="store_true", help="Preview template groups and counts without calling API")
    args = parser.parse_args(argv)

    input_dir = pathlib.Path(args.input_dir)
    if not input_dir.exists() or not input_dir.is_dir():
        raise FileNotFoundError(f"Input directory not found: {input_dir}")

    selected = sample_files_by_group(input_dir, args.limit_per_group, args.seed, args.max_body_chars)
    total = sum(len(v) for v in selected.values())
    print(f"Selected {total} email(s) across {len(selected)} template_group(s):", flush=True)
    for grp, items in selected.items():
        print(f"  - {grp}: {len(items)}", flush=True)

    if args.dry_run:
        print("Dry-run complete (no API calls made).")
        return 0

    api = args.api_url.rstrip("/")
    ok_count = 0
    fail_count = 0

    for grp, items in selected.items():
        for idx, file_path in enumerate(items, start=1):
            file_sha = hashlib.sha256(file_path.read_bytes()).hexdigest()[:24]
            idemp_key = f"dg-import:{args.target_schema}:{file_sha}"
            try:
                body, content_type = build_multipart_upload(file_path, args.target_schema, args.schema_version)
                up_resp = http_json(
                    f"{api}/api/documents/upload",
                    method="POST",
                    body=body,
                    headers={"Content-Type": content_type, "Idempotency-Key": idemp_key},
                    timeout=60,
                )
                doc_id = up_resp["docId"]
                status = normalize_status(up_resp.get("status"))

                # Tag template_group
                http_json(
                    f"{api}/api/documents/{doc_id}/template-group",
                    method="PATCH",
                    body=json.dumps({"templateGroup": grp}).encode("utf-8"),
                    headers={"Content-Type": "application/json"},
                    timeout=30,
                )

                # Parse if newly received
                if status in {"RECEIVED", "PROCESSING_FAILED"}:
                    parse_resp = http_json(
                        f"{api}/api/documents/{doc_id}/parse",
                        method="POST",
                        timeout=120,
                    )
                    status = normalize_status(parse_resp.get("status", status))

                # Optional extraction
                if args.extract and status == "PARSED":
                    q = f"?modelProfile={args.model_profile}" if args.model_profile else ""
                    ext_resp = http_json(
                        f"{api}/api/documents/{doc_id}/extract{q}",
                        method="POST",
                        timeout=300,
                    )
                    status = normalize_status(ext_resp.get("status", status))

                # Optional validation (routes to PENDING_REVIEW or DISPATCH_PENDING)
                if (args.validate or args.extract) and status == "EXTRACTED":
                    val_resp = http_json(
                        f"{api}/api/documents/{doc_id}/validate",
                        method="POST",
                        timeout=60,
                    )
                    status = normalize_status(val_resp.get("status", status))

                ok_count += 1
                print(f"[{grp} {idx}/{len(items)}] {doc_id} -> {status} ({file_path.name[:55]})", flush=True)
            except urllib.error.HTTPError as exc:
                fail_count += 1
                err_body = exc.read().decode("utf-8", errors="replace")[:200]
                print(f"[ERROR] {file_path.name}: HTTP {exc.code} {err_body}", flush=True)
            except Exception as exc:
                fail_count += 1
                print(f"[ERROR] {file_path.name}: {exc}", flush=True)

    print(f"\nImport summary: succeeded={ok_count}, failed={fail_count}")
    return 0 if fail_count == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
