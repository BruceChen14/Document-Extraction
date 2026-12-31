"""
Round 5 Compact Sparse-Ref Dataset Builder for DG_REQUEST_V1.

Transforms the verified clean Round 4 RPA_FLAG_A dataset (`splits_dg_request_v1_r4_sparse`)
into `MODE=EVIDENCE_STRICT_SPARSE_REF` (`splits_dg_request_v1_r5_sparse_ref`):
  - Replaces verbose `evidence: [{"blockId": "...", "quote": "..."}]` with compact `"blockId": "..."`
    (or `"blockIds": [...]` when a field cites multiple blocks), cutting output tokens by ~48-51%.
  - C# `SparseExtractionHydrator` automatically backfills the verbatim `quote` from `DocumentRepresentation`
    using `blockId`, keeping 100% Evidence Integrity validation & UI highlighting intact.
  - Because output tokens drop by ~50%, ALL 4-5 goods training emails (previously skipped at 5,018-6,022 tok)
    now fit comfortably inside `<= 3,913` tokens (< 4,096 LongRoPE short_factor & safe for 8 GB VRAM!).
  - Applies deterministic multi-goods oversampling (2 goods: 3x, 3-5 goods: 4x) on training samples <= 4,096 tokens
    so multi-item emails rise from 7.8% (V4) to ~32% (V5), eliminating V4's early-stop single-item bias.
"""
from __future__ import annotations

import json
import os
import random
import sqlite3
from collections import Counter
from pathlib import Path
from typing import Any

os.environ.setdefault("HF_HOME", r"D:\hf_cache")

from transformers import AutoTokenizer

REPO_ROOT = Path(__file__).resolve().parent.parent
R4_DIR = REPO_ROOT / "training" / "reports" / "splits_dg_request_v1_r4_sparse"
R5_DIR = REPO_ROOT / "training" / "reports" / "splits_dg_request_v1_r5_sparse_ref"
DB_PATH = REPO_ROOT / "backend" / "src" / "DocExtraction.Api" / "data" / "doc_engine.db"

SYS_PROMPT_V5 = "TASK=EXTRACT SCHEMA=DG_REQUEST_V1 VERSION=1.0 MODE=EVIDENCE_STRICT_SPARSE_REF"
MODEL_ID = "microsoft/Phi-4-mini-instruct"
TRAIN_MAX_TOKENS = 4096  # Keep 100% of V5 training rows inside Phi-4-mini LongRoPE short_factor (<=4096)


def to_sparse_ref(obj: Any) -> Any:
    if isinstance(obj, dict):
        if "rawValue" in obj and "evidence" in obj:
            evs = obj.get("evidence") or []
            bids: list[str] = []
            for e in evs:
                if isinstance(e, dict) and e.get("blockId"):
                    b = str(e["blockId"]).strip()
                    if b and b not in bids:
                        bids.append(b)
            out: dict[str, Any] = {"rawValue": obj["rawValue"]}
            if len(bids) == 1:
                out["blockId"] = bids[0]
            elif len(bids) > 1:
                out["blockIds"] = bids
            return out
        return {k: to_sparse_ref(v) for k, v in obj.items()}
    if isinstance(obj, list):
        return [to_sparse_ref(x) for x in obj]
    return obj


SPEC_PATH = REPO_ROOT / "config" / "schemas" / "dg_request_v1" / "spec.json"


def _load_schema_keys() -> tuple[list[str], dict[str, list[str]]]:
    spec = json.loads(SPEC_PATH.read_text(encoding="utf-8"))
    hdr_keys = [f["key"] for f in (spec.get("header") or {}).get("fields") or []]
    grp_keys = {
        g["key"]: [f["key"] for f in g.get("fields") or []]
        for g in spec.get("childGroups") or []
    }
    return hdr_keys, grp_keys


def hydrate_full_gt(obj: Any) -> Any:
    """Hydrate sparse GT into the exact full canonical schema (including NOT_FOUND fields & empty groups)."""
    hdr_keys, grp_keys = _load_schema_keys()

    def _hydrate_scalar(val: Any) -> dict[str, Any]:
        if isinstance(val, dict) and "rawValue" in val:
            out = dict(val)
            rv = out.get("rawValue")
            out.setdefault("status", "PRESENT" if (isinstance(rv, str) and rv.strip()) else "NOT_FOUND")
            out.setdefault("evidence", [])
            return out
        return {"rawValue": None, "status": "NOT_FOUND", "evidence": []}

    if not isinstance(obj, dict):
        return obj

    full: dict[str, Any] = {
        "schema": obj.get("schema", "DG_REQUEST_V1"),
        "schemaVersion": obj.get("schemaVersion", "1.0"),
    }
    for k in hdr_keys:
        full[k] = _hydrate_scalar(obj.get(k)) if k in obj else {"rawValue": None, "status": "NOT_FOUND", "evidence": []}

    for g_key, f_keys in grp_keys.items():
        g_raw = obj.get(g_key)
        raw_items = (g_raw.get("items") if isinstance(g_raw, dict) else None) or []
        hydrated_items = []
        for row in raw_items:
            if not isinstance(row, dict):
                continue
            h_row = {}
            for fk in f_keys:
                h_row[fk] = _hydrate_scalar(row.get(fk)) if fk in row else {"rawValue": None, "status": "NOT_FOUND", "evidence": []}
            hydrated_items.append(h_row)
        full[g_key] = {
            "status": "PRESENT" if hydrated_items else "NOT_FOUND",
            "items": hydrated_items,
            "evidence": (g_raw.get("evidence") if isinstance(g_raw, dict) else None) or [],
        }
    return full


def load_jsonl(path: Path) -> list[dict[str, Any]]:
    return [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines() if line.strip()]


def write_jsonl(path: Path, records: list[dict[str, Any]]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("w", encoding="utf-8") as f:
        for rec in records:
            f.write(json.dumps(rec, ensure_ascii=False) + "\n")


def convert_record(rec: dict[str, Any], tokenizer: Any) -> tuple[dict[str, Any], int, int]:
    msgs = rec["messages"]
    asst_obj = json.loads(msgs[-1]["content"])
    compact_asst = to_sparse_ref(asst_obj)
    new_msgs = [
        {"role": "system", "content": SYS_PROMPT_V5},
        {"role": "user", "content": msgs[1]["content"]},
        {"role": "assistant", "content": json.dumps(compact_asst, ensure_ascii=False)},
    ]
    full_text = tokenizer.apply_chat_template(new_msgs, tokenize=False, add_generation_prompt=False)
    total_toks = len(tokenizer(full_text, add_special_tokens=False)["input_ids"])
    goods_count = len((compact_asst.get("goods") or {}).get("items") or [])

    out = dict(rec)
    out["output_format"] = "sparse_ref"
    out["goods_count"] = goods_count
    out["total_tokens"] = total_toks
    out["messages"] = new_msgs
    return out, total_toks, goods_count


def main() -> int:
    tokenizer = AutoTokenizer.from_pretrained(MODEL_ID, local_files_only=True)

    r4_train = load_jsonl(R4_DIR / "train.jsonl")
    r4_val = load_jsonl(R4_DIR / "val.jsonl")

    train_unique: list[dict[str, Any]] = []
    train_oversampled: list[dict[str, Any]] = []
    skipped_train: list[tuple[str, int, int]] = []

    for rec in r4_train:
        conv, toks, ng = convert_record(rec, tokenizer)
        train_unique.append(conv)
        if toks > TRAIN_MAX_TOKENS:
            skipped_train.append((conv["sample_id"], ng, toks))
            continue

        # Multi-goods oversampling: 1 good -> 1x, 2 goods -> 3x, 3-5 goods -> 4x
        mult = 1 if ng <= 1 else (3 if ng == 2 else 4)
        for rep_idx in range(mult):
            row = dict(conv)
            if rep_idx > 0:
                row["sample_id"] = f"{conv['sample_id']}__os{rep_idx}"
                row["oversampled_copy"] = rep_idx
            train_oversampled.append(row)

    # Deterministic shuffle so oversampled multi-goods copies are evenly distributed across steps
    rng = random.Random(42)
    rng.shuffle(train_oversampled)

    val_compact: list[dict[str, Any]] = []
    for rec in r4_val:
        conv, _, _ = convert_record(rec, tokenizer)
        val_compact.append(conv)

    # Also emit hydrated full-GT benchmark file for the 10 in-DB strict-unseen validation docs
    conn = sqlite3.connect(str(DB_PATH))
    try:
        db_by_fn = {
            fn: did for did, fn in conn.execute("SELECT doc_id, original_filename FROM documents").fetchall()
        }
    finally:
        conn.close()

    val_in_db_full_gt: list[dict[str, Any]] = []
    for rec in r4_val:
        did = db_by_fn.get(rec.get("source_filename", ""))
        if not did:
            continue
        msgs = rec["messages"]
        full_gt_obj = hydrate_full_gt(json.loads(msgs[-1]["content"]))
        eval_rec = dict(rec)
        eval_rec["r4_ref_id"] = rec["sample_id"]
        eval_rec["sample_id"] = did
        eval_rec["messages"] = [
            {"role": "system", "content": SYS_PROMPT_V5},
            {"role": "user", "content": msgs[1]["content"]},
            {"role": "assistant", "content": json.dumps(full_gt_obj, ensure_ascii=False)},
        ]
        val_in_db_full_gt.append(eval_rec)

    write_jsonl(R5_DIR / "train_unique.jsonl", train_unique)
    write_jsonl(R5_DIR / "train.jsonl", train_oversampled)
    write_jsonl(R5_DIR / "val.jsonl", val_compact)
    write_jsonl(R5_DIR / "val_eval_in_db_10_full_gt.jsonl", val_in_db_full_gt)

    c_all = Counter(r["goods_count"] for r in train_unique if r["total_tokens"] <= TRAIN_MAX_TOKENS)
    c_os = Counter(r["goods_count"] for r in train_oversampled)
    c_val = Counter(r["goods_count"] for r in val_compact)
    multi_pct = sum(v for k, v in c_os.items() if k >= 2) / max(1, len(train_oversampled)) * 100.0
    max_train_tok = max(r["total_tokens"] for r in train_oversampled)
    max_val_tok = max(r["total_tokens"] for r in val_compact)

    print("=== ROUND 5 COMPACT SPARSE-REF DATASET BUILT ===")
    print(f"Train unique <= {TRAIN_MAX_TOKENS}: {sum(c_all.values())}/{len(train_unique)} | goods={dict(sorted(c_all.items()))}")
    print(f"Train oversampled: {len(train_oversampled)} rows | goods={dict(sorted(c_os.items()))} | multi_goods={multi_pct:.1f}% | max_tok={max_train_tok}")
    print(f"Skipped > {TRAIN_MAX_TOKENS}: {skipped_train}")
    print(f"Val: {len(val_compact)} rows | goods={dict(sorted(c_val.items()))} | max_tok={max_val_tok}")
    print(f"Val in-DB full GT benchmark: {len(val_in_db_full_gt)} rows -> {R5_DIR / 'val_eval_in_db_10_full_gt.jsonl'}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
