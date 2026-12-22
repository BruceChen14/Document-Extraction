"""
V2-5 Dataset Flywheel Exporter & Leak-Free Grouped Split Tool.

Exports verified extraction records (DerivedText -> VerifiedExtractionJson) into
standard ChatML JSONL format with character-level parity to C#
PromptAssemblyService.BuildMinimalSystemHeader(...), and performs deterministic
Grouped Split strictly by `template_group` to eliminate Template Leakage.

Usage examples:
    # Export from running Backend API + produce grouped splits:
    python training/export_dataset.py \
        --api-url http://127.0.0.1:5106 \
        --target-schema SI_V1 \
        --output training/reports/si_v1_all.jsonl \
        --split-dir training/reports/splits_si_v1

    # Export directly from SQLite DB file:
    python training/export_dataset.py \
        --db-path backend/src/DocExtraction.Api/data/doc_engine.db \
        --storage-root backend/src/DocExtraction.Api/data \
        --output training/reports/all_schemas.jsonl \
        --split-dir training/reports/splits_all
"""
from __future__ import annotations

import argparse
import hashlib
import json
import sqlite3
import urllib.parse
import urllib.request
from collections import defaultdict
from pathlib import Path
from typing import Any, Optional


def build_minimal_system_header(task_id: str, target_schema: str, schema_version: str) -> str:
    """
    MUST stay character-for-character identical to C#
    PromptAssemblyService.BuildMinimalSystemHeader(taskId, targetSchema, schemaVersion)
    to prevent Train-Serve Skew.
    """
    trimmed_task = (task_id or "").strip()
    if not trimmed_task:
        task_action = "EXTRACT"
    elif "." in trimmed_task:
        last_seg = trimmed_task.rsplit(".", 1)[-1]
        task_action = last_seg.upper() if last_seg else "EXTRACT"
    else:
        task_action = trimmed_task.upper()

    norm_schema = (target_schema or "").strip().upper()
    norm_version = (schema_version or "").strip()
    return f"TASK={task_action} SCHEMA={norm_schema} VERSION={norm_version} MODE=EVIDENCE_STRICT"


def export_from_api(
    api_url: str,
    target_schema: Optional[str] = None,
    template_group: Optional[str] = None,
    only_human_corrected: bool = False,
) -> list[dict[str, Any]]:
    params: dict[str, str] = {"format": "jsonl"}
    if target_schema:
        params["targetSchema"] = target_schema
    if template_group:
        params["templateGroup"] = template_group
    if only_human_corrected:
        params["onlyHumanCorrected"] = "true"

    url = f"{api_url.rstrip('/')}/api/dataset/export?{urllib.parse.urlencode(params)}"
    with urllib.request.urlopen(url, timeout=60) as resp:
        text = resp.read().decode("utf-8")

    records: list[dict[str, Any]] = []
    for line in text.splitlines():
        line = line.strip()
        if line:
            records.append(json.loads(line))
    return records


def export_from_sqlite(
    db_path: str | Path,
    storage_root: str | Path,
    target_schema: Optional[str] = None,
    template_group: Optional[str] = None,
    only_human_corrected: bool = False,
) -> list[dict[str, Any]]:
    db_file = Path(db_path)
    storage = Path(storage_root)
    if not db_file.exists():
        raise FileNotFoundError(f"SQLite database not found at '{db_file}'.")

    conn = sqlite3.connect(str(db_file))
    conn.row_factory = sqlite3.Row
    try:
        query = """
            SELECT doc_id, target_schema, schema_version, source_type,
                   derived_text_path, verified_extraction_json, template_group,
                   human_approved_at
            FROM documents
            WHERE verified_extraction_json IS NOT NULL
              AND TRIM(verified_extraction_json) != ''
        """
        args: list[Any] = []
        if target_schema:
            query += " AND UPPER(target_schema) = UPPER(?)"
            args.append(target_schema.strip())
        if template_group:
            query += " AND UPPER(COALESCE(template_group, '')) = UPPER(?)"
            args.append(template_group.strip())
        query += " ORDER BY created_at ASC"

        rows = conn.execute(query, args).fetchall()

        # Pre-load FIELD_MODIFIED audits per doc_id
        audit_map: dict[str, list[str]] = defaultdict(list)
        try:
            for arow in conn.execute(
                "SELECT doc_id, field_path FROM review_audit WHERE action = 'FIELD_MODIFIED' AND field_path IS NOT NULL"
            ):
                fp = str(arow["field_path"]).strip()
                if fp and fp not in audit_map[arow["doc_id"]]:
                    audit_map[arow["doc_id"]].append(fp)
        except sqlite3.OperationalError:
            pass

        records: list[dict[str, Any]] = []
        for row in rows:
            doc_id = row["doc_id"]
            corrected_fields = sorted(audit_map.get(doc_id, []))
            was_human_corrected = bool(row["human_approved_at"]) and len(corrected_fields) > 0
            if only_human_corrected and not was_human_corrected:
                continue

            derived_rel = row["derived_text_path"]
            if not derived_rel:
                continue
            derived_file = Path(derived_rel)
            if not derived_file.is_absolute():
                derived_file = storage / derived_rel
            if not derived_file.exists():
                continue

            derived_text = derived_file.read_text(encoding="utf-8").strip()
            if not derived_text:
                continue

            t_schema = row["target_schema"]
            s_ver = row["schema_version"] or "1.0"
            t_group = (row["template_group"] or "").strip() or "UNGROUPED"

            records.append(
                {
                    "sample_id": doc_id,
                    "task_id": "shipping.document.extract",
                    "target_schema": t_schema,
                    "schema_version": s_ver,
                    "source_type": row["source_type"],
                    "template_group": t_group,
                    "was_human_corrected": was_human_corrected,
                    "corrected_fields": corrected_fields,
                    "messages": [
                        {
                            "role": "system",
                            "content": build_minimal_system_header("shipping.document.extract", t_schema, s_ver),
                        },
                        {
                            "role": "user",
                            "content": f"<TARGET_DOCUMENT>\n{derived_text}\n</TARGET_DOCUMENT>",
                        },
                        {
                            "role": "assistant",
                            "content": row["verified_extraction_json"].strip(),
                        },
                    ],
                }
            )
        return records
    finally:
        conn.close()


def grouped_split(
    records: list[dict[str, Any]],
    train_ratio: float = 0.70,
    val_ratio: float = 0.15,
    seed: str = "v2-grouped-split",
) -> tuple[list[dict[str, Any]], list[dict[str, Any]], list[dict[str, Any]], dict[str, Any]]:
    """
    Deterministic Grouped Split strictly by (target_schema, template_group) so NO template_group
    can ever appear in more than one split (prevents Template Leakage).
    """
    if train_ratio <= 0 or val_ratio < 0 or (train_ratio + val_ratio) >= 1.0:
        raise ValueError("Ratios must satisfy train_ratio > 0, val_ratio >= 0, and train_ratio + val_ratio < 1.0.")

    by_schema: dict[str, dict[str, list[dict[str, Any]]]] = defaultdict(lambda: defaultdict(list))
    for rec in records:
        schema = str(rec.get("target_schema") or "UNKNOWN")
        group = str(rec.get("template_group") or "UNGROUPED").strip() or "UNGROUPED"
        by_schema[schema][group].append(rec)

    train_set: list[dict[str, Any]] = []
    val_set: list[dict[str, Any]] = []
    test_set: list[dict[str, Any]] = []
    schema_summaries: dict[str, Any] = {}

    for schema, group_map in sorted(by_schema.items()):
        # Deterministically order groups via stable SHA-256 hash with seed
        ordered_groups = sorted(
            group_map.keys(),
            key=lambda g: hashlib.sha256(f"{seed}:{schema}:{g}".encode("utf-8")).hexdigest(),
        )

        total_docs = sum(len(group_map[g]) for g in ordered_groups)
        target_train = total_docs * train_ratio
        target_val = total_docs * val_ratio

        s_train_groups: list[str] = []
        s_val_groups: list[str] = []
        s_test_groups: list[str] = []
        train_cnt = 0
        val_cnt = 0
        test_cnt = 0

        # Ensure locked_test gets at least 1 group when >= 2 groups exist, and val gets >= 1 when >= 3 groups exist
        num_groups = len(ordered_groups)
        if num_groups == 1:
            g = ordered_groups[0]
            train_set.extend(group_map[g])
            s_train_groups.append(g)
            train_cnt += len(group_map[g])
        elif num_groups == 2:
            g_train, g_test = ordered_groups[0], ordered_groups[1]
            train_set.extend(group_map[g_train])
            s_train_groups.append(g_train)
            train_cnt += len(group_map[g_train])

            test_set.extend(group_map[g_test])
            s_test_groups.append(g_test)
            test_cnt += len(group_map[g_test])
        else:
            # Reserve last group for locked_test and second-to-last for val first so neither is starved
            reserved_test = ordered_groups[-1]
            reserved_val = ordered_groups[-2]
            remaining = ordered_groups[:-2]

            test_set.extend(group_map[reserved_test])
            s_test_groups.append(reserved_test)
            test_cnt += len(group_map[reserved_test])

            val_set.extend(group_map[reserved_val])
            s_val_groups.append(reserved_val)
            val_cnt += len(group_map[reserved_val])

            for g in remaining:
                items = group_map[g]
                if train_cnt < target_train:
                    train_set.extend(items)
                    s_train_groups.append(g)
                    train_cnt += len(items)
                elif val_cnt < target_val:
                    val_set.extend(items)
                    s_val_groups.append(g)
                    val_cnt += len(items)
                else:
                    test_set.extend(items)
                    s_test_groups.append(g)
                    test_cnt += len(items)

        # Hard leakage assertion
        overlap_tv = set(s_train_groups) & set(s_val_groups)
        overlap_tt = set(s_train_groups) & set(s_test_groups)
        overlap_vt = set(s_val_groups) & set(s_test_groups)
        if overlap_tv or overlap_tt or overlap_vt:
            raise AssertionError(f"Template group leakage detected for schema '{schema}'!")

        schema_summaries[schema] = {
            "total_samples": total_docs,
            "total_groups": num_groups,
            "train_samples": train_cnt,
            "val_samples": val_cnt,
            "locked_test_samples": test_cnt,
            "train_groups": s_train_groups,
            "val_groups": s_val_groups,
            "locked_test_groups": s_test_groups,
            "template_leakage_detected": False,
        }

    report = {
        "total_samples": len(records),
        "train_count": len(train_set),
        "val_count": len(val_set),
        "locked_test_count": len(test_set),
        "train_ratio": train_ratio,
        "val_ratio": val_ratio,
        "seed": seed,
        "by_schema": schema_summaries,
    }
    return train_set, val_set, test_set, report


def write_jsonl(path: str | Path, records: list[dict[str, Any]]) -> None:
    out = Path(path)
    out.parent.mkdir(parents=True, exist_ok=True)
    with out.open("w", encoding="utf-8") as f:
        for rec in records:
            f.write(json.dumps(rec, ensure_ascii=False) + "\n")


def main(argv: Optional[list[str]] = None) -> int:
    parser = argparse.ArgumentParser(description="Export verified extraction dataset (ChatML JSONL) + Grouped Split")
    src = parser.add_mutually_exclusive_group(required=True)
    src.add_argument("--api-url", help="Running Backend API base URL (e.g. http://127.0.0.1:5106)")
    src.add_argument("--db-path", help="Path to local SQLite doc_engine.db")
    parser.add_argument("--storage-root", default="./backend/src/DocExtraction.Api/data", help="Storage root when using --db-path")
    parser.add_argument("--target-schema", default=None, help="Filter by target_schema (e.g. SI_V1, OOG_V1, DG_BOOKING_V1)")
    parser.add_argument("--template-group", default=None, help="Filter by template_group")
    parser.add_argument("--only-human-corrected", action="store_true", help="Export only human-corrected samples")
    parser.add_argument("--output", required=True, help="Output JSONL file path")
    parser.add_argument("--split-dir", default=None, help="Optional directory to write grouped train/val/locked_test JSONL splits")
    parser.add_argument("--train-ratio", type=float, default=0.70)
    parser.add_argument("--val-ratio", type=float, default=0.15)
    parser.add_argument("--seed", default="v2-grouped-split")
    args = parser.parse_args(argv)

    if args.api_url:
        records = export_from_api(
            api_url=args.api_url,
            target_schema=args.target_schema,
            template_group=args.template_group,
            only_human_corrected=args.only_human_corrected,
        )
    else:
        records = export_from_sqlite(
            db_path=args.db_path,
            storage_root=args.storage_root,
            target_schema=args.target_schema,
            template_group=args.template_group,
            only_human_corrected=args.only_human_corrected,
        )

    write_jsonl(args.output, records)
    print(f"Exported {len(records)} verified sample(s) -> {args.output}")

    if args.split_dir:
        split_root = Path(args.split_dir)
        train_set, val_set, test_set, report = grouped_split(
            records,
            train_ratio=args.train_ratio,
            val_ratio=args.val_ratio,
            seed=args.seed,
        )
        write_jsonl(split_root / "train.jsonl", train_set)
        write_jsonl(split_root / "val.jsonl", val_set)
        write_jsonl(split_root / "locked_test.jsonl", test_set)
        (split_root / "split_report.json").write_text(
            json.dumps(report, indent=2, ensure_ascii=False),
            encoding="utf-8",
        )
        print(
            f"Grouped Split complete (zero template leakage): "
            f"train={len(train_set)}, val={len(val_set)}, locked_test={len(test_set)} -> {split_root}"
        )

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
