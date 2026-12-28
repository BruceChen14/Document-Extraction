"""
V2-5 / V2-6 Locked Benchmark Evaluation Harness (Round 3 Upgraded).

Evaluates one or more Model Registry profiles against a locked benchmark JSONL
by invoking POST /api/tasks/shipping.document.extract/execute with `dryRun: true`
(stateless — never mutates document status or enqueues Outbox messages).

Round 3 Upgrades:
- Leaf-level non-empty cell Precision / Recall / F1 (strict & numeric-normalized)
  in addition to legacy top-level key exact match.
- Greedy optimal row alignment for repeating child tables.
- Schema-aware Evidence Validity (unknown/misplaced keys outside the schema are
  never rewarded as valid evidence).
- Real wall-clock duration recording on timeouts + separate `avg_completed_duration_ms`
  and `completion_rate` so timeouts never skew latency downward.
- Accurate `blocking_issue_count` reading `validation.blockingErrorCount` and
  first-non-null `inference_mode` / `model_name` aggregation.
- Optional VRAM handoff (`--unload-ollama-url`, `--unload-hf-url`) between profiles
  for single-GPU 8GB setups.
- Offline `--recompute <report.json>` mode to re-score historical reports.
"""
from __future__ import annotations

import argparse
import json
import math
import re
import time
import urllib.error
import urllib.request
from collections import defaultdict
from datetime import datetime, timezone
from decimal import Decimal, InvalidOperation
from pathlib import Path
from typing import Any, Callable, Optional

EVIDENCE_ERROR_CODES = {
    "INVALID_EVIDENCE_ID",
    "EVIDENCE_QUOTE_MISMATCH",
    "EVIDENCE_VALUE_MISMATCH",
    "MISSING_EVIDENCE",
}

MULTI_SPACE_RE = re.compile(r"\s+")
NUMERIC_WITH_PUNCT_RE = re.compile(r"^[+-]?(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d+)?$")


def wilson_ci(successes: int, total: int, z: float = 1.96) -> tuple[float, float]:
    if total <= 0:
        return (0.0, 0.0)
    n = float(total)
    p = max(0.0, min(1.0, successes / n))
    z2 = z * z
    denom = 1.0 + z2 / n
    center = (p + z2 / (2.0 * n)) / denom
    margin = z * math.sqrt((p * (1.0 - p) + z2 / (4.0 * n)) / n) / denom
    return (round(max(0.0, center - margin), 4), round(min(1.0, center + margin), 4))


def _norm_text(val: Any) -> Optional[str]:
    if val is None:
        return None
    s = MULTI_SPACE_RE.sub(" ", str(val).strip())
    return s.upper() if s else None


def _norm_text_numeric(val: Any) -> Optional[str]:
    """
    Like _norm_text, but normalizes formatted decimal/comma numbers
    (e.g. '8,360.000' -> '8360', '4,669.50' -> '4669.5') while keeping
    pure digit codes with leading zeros (e.g. '0123') untouched.
    """
    s = _norm_text(val)
    if s is None:
        return None
    if ("," in s or "." in s) and NUMERIC_WITH_PUNCT_RE.match(s):
        try:
            d = Decimal(s.replace(",", "")).normalize()
            # Avoid scientific notation like '2.4E+4'
            text = format(d, "f")
            if "." in text:
                text = text.rstrip("0").rstrip(".")
            return text if text != "-0" else "0"
        except InvalidOperation:
            return s
    return s


def _extract_field_signature(obj: Any, numeric_norm: bool = False) -> Any:
    """
    Canonical comparable signature of a raw extraction field or repeating child group,
    ignoring whitespace variations and JSON key ordering.
    """
    norm_fn = _norm_text_numeric if numeric_norm else _norm_text
    if not isinstance(obj, dict):
        return norm_fn(obj)

    if "items" in obj and isinstance(obj["items"], list):
        item_sigs = []
        for row in obj["items"]:
            if not isinstance(row, dict):
                continue
            row_sig = tuple(
                (k, _extract_field_signature(v, numeric_norm=numeric_norm))
                for k, v in sorted(row.items())
            )
            item_sigs.append(row_sig)
        return tuple(sorted(item_sigs))

    status = str(obj.get("status") or "").upper()
    raw_val = norm_fn(obj.get("rawValue")) if status == "PRESENT" else None
    return (status, raw_val)


def compare_extraction_json(predicted_json: Optional[str], truth_json: str) -> tuple[bool, int, int]:
    """
    Legacy top-level key exact match comparison (kept for backward compatibility).
    Returns (is_doc_exact_match, matched_top_keys, total_top_keys).
    """
    truth = json.loads(truth_json)
    truth_keys = [k for k in truth.keys() if k not in {"schema", "schemaVersion"}]
    if not truth_keys:
        return (False, 0, 0)

    if not predicted_json:
        return (False, 0, len(truth_keys))

    try:
        pred = json.loads(predicted_json)
        if not isinstance(pred, dict):
            return (False, 0, len(truth_keys))
    except json.JSONDecodeError:
        return (False, 0, len(truth_keys))

    matched = 0
    for key in truth_keys:
        if _extract_field_signature(pred.get(key)) == _extract_field_signature(truth.get(key)):
            matched += 1

    return (matched == len(truth_keys), matched, len(truth_keys))


def _row_present_map(row: Any, norm_fn: Callable[[Any], Optional[str]]) -> dict[str, Optional[str]]:
    if not isinstance(row, dict):
        return {}
    out: dict[str, Optional[str]] = {}
    for k, v in row.items():
        if isinstance(v, dict) and str(v.get("status") or "").upper() == "PRESENT":
            nv = norm_fn(v.get("rawValue"))
            if nv is not None:
                out[k] = nv
    return out


def _align_and_score_rows(
    gt_items: list[Any],
    pred_items: list[Any],
    norm_fn: Callable[[Any], Optional[str]],
) -> tuple[int, int, int]:
    """
    Greedily aligns repeating child-table rows by maximum cell overlap so row
    reordering is not unfairly penalized. Returns (tp, gt_present, pred_present).
    """
    gt_maps = [_row_present_map(r, norm_fn) for r in gt_items if isinstance(r, dict)]
    pr_maps = [_row_present_map(r, norm_fn) for r in pred_items if isinstance(r, dict)]

    gt_present = sum(len(m) for m in gt_maps)
    pred_present = sum(len(m) for m in pr_maps)

    if not gt_maps or not pr_maps:
        return (0, gt_present, pred_present)

    # Compute pairwise match counts
    pairs: list[tuple[int, int, int]] = []
    for gi, gm in enumerate(gt_maps):
        for pi, pm in enumerate(pr_maps):
            matches = sum(1 for k, gv in gm.items() if pm.get(k) == gv)
            pairs.append((matches, gi, pi))

    pairs.sort(key=lambda x: (-x[0], x[1], x[2]))
    used_g: set[int] = set()
    used_p: set[int] = set()
    tp = 0
    for matches, gi, pi in pairs:
        if gi in used_g or pi in used_p:
            continue
        used_g.add(gi)
        used_p.add(pi)
        tp += matches

    return (tp, gt_present, pred_present)


def compare_leaf_cells(
    predicted_json: Optional[str],
    truth_json: str,
    numeric_norm: bool = False,
) -> dict[str, Any]:
    """
    Compares predicted JSON against Ground Truth at the individual non-empty leaf-cell level.
    Empty/NOT_FOUND fields never inflate the score; extra hallucinated keys in pred reduce Precision.
    """
    norm_fn = _norm_text_numeric if numeric_norm else _norm_text
    truth = json.loads(truth_json)
    pred = _parse_json_safe(predicted_json)

    tp = 0
    gt_present = 0
    pred_present = 0

    truth_keys = {k for k in truth.keys() if k not in {"schema", "schemaVersion"}}
    pred_keys = {k for k in pred.keys() if k not in {"schema", "schemaVersion"}} if isinstance(pred, dict) else set()

    for key in truth_keys:
        tv = truth.get(key)
        pv = pred.get(key) if isinstance(pred, dict) else None

        if isinstance(tv, dict) and isinstance(tv.get("items"), list):
            gt_items = tv["items"]
            pr_items = pv["items"] if isinstance(pv, dict) and isinstance(pv.get("items"), list) else []
            r_tp, r_gt, r_pr = _align_and_score_rows(gt_items, pr_items, norm_fn)
            tp += r_tp
            gt_present += r_gt
            pred_present += r_pr
            # If pred emitted a scalar dict instead of items array on a group key, count it as spurious pred cell
            if isinstance(pv, dict) and "items" not in pv and str(pv.get("status") or "").upper() == "PRESENT":
                if norm_fn(pv.get("rawValue")) is not None:
                    pred_present += 1
        else:
            gt_val = norm_fn(tv.get("rawValue")) if isinstance(tv, dict) and str(tv.get("status") or "").upper() == "PRESENT" else None
            pr_val = norm_fn(pv.get("rawValue")) if isinstance(pv, dict) and str(pv.get("status") or "").upper() == "PRESENT" else None
            if gt_val is not None:
                gt_present += 1
            if pr_val is not None:
                pred_present += 1
            if gt_val is not None and pr_val is not None and gt_val == pr_val:
                tp += 1

    # Penalize completely unknown top-level keys invented by the model
    if isinstance(pred, dict):
        for extra_k in pred_keys - truth_keys:
            ev = pred.get(extra_k)
            if isinstance(ev, dict) and isinstance(ev.get("items"), list):
                for row in ev["items"]:
                    pred_present += len(_row_present_map(row, norm_fn))
            elif isinstance(ev, dict) and str(ev.get("status") or "").upper() == "PRESENT":
                if norm_fn(ev.get("rawValue")) is not None:
                    pred_present += 1

    precision = round(tp / pred_present, 4) if pred_present else 0.0
    recall = round(tp / gt_present, 4) if gt_present else (1.0 if pred_present == 0 else 0.0)
    f1 = round(2 * tp / (gt_present + pred_present), 4) if (gt_present + pred_present) else 1.0
    return {
        "tp": tp,
        "gt_present": gt_present,
        "pred_present": pred_present,
        "precision": precision,
        "recall": recall,
        "f1": f1,
    }


def _infer_allowed_schema_keys(truth_json: Optional[str]) -> Optional[tuple[set[str], dict[str, set[str]]]]:
    """
    Infers allowed top-level scalar keys and per-child-group sub-keys from canonical truth JSON
    (or returns None if unavailable). Used to stop misplaced/hallucinated keys from scoring
    as valid evidence.
    """
    truth = _parse_json_safe(truth_json)
    if not truth:
        return None
    scalars: set[str] = set()
    groups: dict[str, set[str]] = {}
    for k, v in truth.items():
        if k in {"schema", "schemaVersion"} or not isinstance(v, dict):
            continue
        if isinstance(v.get("items"), list):
            sub: set[str] = set()
            for item in v["items"]:
                if isinstance(item, dict):
                    sub.update(item.keys())
            groups[k] = sub
        else:
            scalars.add(k)
    return scalars, groups


def load_schema_allowed_keys(spec_path: Optional[str | Path]) -> Optional[tuple[set[str], dict[str, set[str]]]]:
    if not spec_path:
        return None
    p = Path(spec_path)
    if not p.exists():
        return None
    spec = json.loads(p.read_text(encoding="utf-8"))
    scalars = {f["key"] for f in (spec.get("header") or {}).get("fields", []) if "key" in f}
    groups: dict[str, set[str]] = {}
    for g in spec.get("childGroups") or []:
        if "key" in g:
            groups[g["key"]] = {f["key"] for f in g.get("fields", []) if "key" in f}
    return scalars, groups


def count_present_fields(
    draft_json: Optional[str],
    allowed_schema: Optional[tuple[set[str], dict[str, set[str]]]] = None,
) -> tuple[list[str], list[str]]:
    """
    Returns (schema_valid_present_paths, illegal_present_paths).
    When allowed_schema is provided, any PRESENT key not belonging to the schema
    (or stuffed inside the wrong child group) is placed in illegal_present_paths
    so it can never be credited as valid evidence.
    """
    obj = _parse_json_safe(draft_json)
    if not obj:
        return [], []

    valid_paths: list[str] = []
    illegal_paths: list[str] = []
    allowed_scalars, allowed_groups = allowed_schema if allowed_schema else (None, None)

    for key, val in obj.items():
        if key in {"schema", "schemaVersion"} or not isinstance(val, dict):
            continue
        if "items" in val and isinstance(val["items"], list):
            group_allowed = allowed_groups.get(key) if allowed_groups is not None else None
            is_known_group = (allowed_groups is None) or (key in allowed_groups)
            for idx, item in enumerate(val["items"]):
                if not isinstance(item, dict):
                    continue
                for sub_k, sub_v in item.items():
                    if isinstance(sub_v, dict) and str(sub_v.get("status") or "").upper() == "PRESENT":
                        path = f"{key}.items[{idx}].{sub_k}"
                        if not is_known_group or (group_allowed is not None and len(group_allowed) > 0 and sub_k not in group_allowed):
                            illegal_paths.append(path)
                        else:
                            valid_paths.append(path)
        elif str(val.get("status") or "").upper() == "PRESENT":
            if allowed_scalars is not None and key not in allowed_scalars:
                illegal_paths.append(key)
            else:
                valid_paths.append(key)
    return valid_paths, illegal_paths


def unload_ollama_model(ollama_url: str, model_name: Optional[str]) -> None:
    """Explicitly releases VRAM in Ollama (keep_alive=0) before switching to another server."""
    if not ollama_url or not model_name:
        return
    url = f"{ollama_url.rstrip('/')}/api/generate"
    payload = json.dumps({"model": model_name, "keep_alive": 0}).encode("utf-8")
    req = urllib.request.Request(url, data=payload, headers={"Content-Type": "application/json"}, method="POST")
    try:
        with urllib.request.urlopen(req, timeout=15):
            pass
    except Exception:
        pass


def unload_hf_server(hf_url: str) -> None:
    """Calls POST /unload on local PyTorch HF server to free 8GB RTX 5060 VRAM."""
    if not hf_url:
        return
    url = f"{hf_url.rstrip('/')}/unload"
    req = urllib.request.Request(url, data=b"{}", headers={"Content-Type": "application/json"}, method="POST")
    try:
        with urllib.request.urlopen(req, timeout=15):
            pass
    except Exception:
        pass


def invoke_dry_run_api(api_url: str, doc_id: str, target_schema: str, profile_id: str, timeout_s: int = 260) -> dict[str, Any]:
    url = f"{api_url.rstrip('/')}/api/tasks/shipping.document.extract/execute"
    payload = json.dumps(
        {
            "docId": doc_id,
            "targetSchema": target_schema,
            "modelProfileOverride": profile_id,
            "dryRun": True,
        }
    ).encode("utf-8")

    req = urllib.request.Request(
        url,
        data=payload,
        headers={"Content-Type": "application/json"},
        method="POST",
    )
    t0 = time.monotonic()
    try:
        with urllib.request.urlopen(req, timeout=timeout_s) as resp:
            return json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as ex:
        elapsed_ms = int((time.monotonic() - t0) * 1000)
        body = ex.read().decode("utf-8", errors="replace")
        return {
            "success": False,
            "durationMs": elapsed_ms,
            "errorCode": f"HTTP_{ex.code}",
            "errorMessage": body[:500],
        }
    except Exception as ex:
        elapsed_ms = int((time.monotonic() - t0) * 1000)
        return {
            "success": False,
            "durationMs": elapsed_ms,
            "errorCode": "CLIENT_TIMEOUT_OR_ERROR",
            "errorMessage": str(ex)[:500],
        }


def _extract_blocking_count(validation: dict[str, Any]) -> int:
    if "blockingErrorCount" in validation and validation["blockingErrorCount"] is not None:
        try:
            return int(validation["blockingErrorCount"])
        except (TypeError, ValueError):
            pass
    issues = validation.get("issues") or []
    cnt = 0
    for i in issues:
        sev = i.get("severity")
        if isinstance(sev, str) and sev.upper() in {"BLOCKING", "BLOCKING_ERROR"}:
            cnt += 1
        elif isinstance(sev, int) and sev == 0:
            # C# ValidationSeverity.BLOCKING_ERROR == 0
            cnt += 1
    return cnt


def _aggregate_buckets(
    buckets: dict[tuple[str, str], list[dict[str, Any]]],
    profiles: list[str],
    total_samples: int,
    sample_details: list[dict[str, Any]],
) -> dict[str, Any]:
    rows: list[dict[str, Any]] = []
    for (schema, profile_id), items in sorted(buckets.items()):
        total_docs = len(items)
        completed_items = [x for x in items if x["completed"]]
        completed_docs = len(completed_items)

        doc_matches = sum(1 for x in items if x["doc_exact_match"])
        ci_lo, ci_hi = wilson_ci(doc_matches, total_docs)

        # Legacy top-level key exact match
        total_f = sum(x["total_fields"] for x in items)
        matched_f = sum(x["matched_fields"] for x in items)

        # Leaf-level non-empty cell metrics (strict & numeric-normalized)
        ls_tp = sum(x["leaf_strict_tp"] for x in items)
        ls_gt = sum(x["leaf_strict_gt"] for x in items)
        ls_pr = sum(x["leaf_strict_pred"] for x in items)
        leaf_strict_p = round(ls_tp / ls_pr, 4) if ls_pr else 0.0
        leaf_strict_r = round(ls_tp / ls_gt, 4) if ls_gt else 0.0
        leaf_strict_f1 = round(2 * ls_tp / (ls_gt + ls_pr), 4) if (ls_gt + ls_pr) else 0.0

        ln_tp = sum(x["leaf_norm_tp"] for x in items)
        ln_gt = sum(x["leaf_norm_gt"] for x in items)
        ln_pr = sum(x["leaf_norm_pred"] for x in items)
        leaf_norm_p = round(ln_tp / ln_pr, 4) if ln_pr else 0.0
        leaf_norm_r = round(ln_tp / ln_gt, 4) if ln_gt else 0.0
        leaf_norm_f1 = round(2 * ln_tp / (ln_gt + ln_pr), 4) if (ln_gt + ln_pr) else 0.0

        # Evidence validity: illegal/misplaced keys count in denominator (present_fields) and NOT in valid_ev
        total_ev = sum(x["present_fields"] for x in items)
        valid_ev = sum(x["valid_evidence_fields"] for x in items)
        illegal_ev = sum(x.get("illegal_present_fields", 0) for x in items)
        # End-to-end evidence rate also penalizes missing/timed-out docs using max(present_fields, gt_present)
        e2e_ev_denom = sum(max(x["present_fields"], x["leaf_strict_gt"]) for x in items)

        auto_approved = sum(1 for x in items if x["is_auto_approvable"])
        false_auto = sum(1 for x in items if x["false_auto_approval"])

        avg_all_ms = round(sum(x["duration_ms"] for x in items) / total_docs, 1) if total_docs else 0.0
        comp_durs = [x["duration_ms"] for x in completed_items if x["duration_ms"] > 0]
        avg_completed_ms = round(sum(comp_durs) / len(comp_durs), 1) if comp_durs else 0.0

        pt_vals = [x["prompt_tokens"] for x in items if x["prompt_tokens"] is not None]
        ct_vals = [x["completion_tokens"] for x in items if x["completion_tokens"] is not None]

        first_model = next((x.get("model_name") for x in items if x.get("model_name")), None)
        first_mode = next((x.get("inference_mode") for x in items if x.get("inference_mode")), None)

        rows.append(
            {
                "target_schema": schema,
                "profile_id": profile_id,
                "model_name": first_model,
                "inference_mode": first_mode,
                "samples": total_docs,
                "completed_count": completed_docs,
                "completion_rate": round(completed_docs / total_docs, 4) if total_docs else 0.0,
                "doc_exact_match_count": doc_matches,
                "doc_exact_match_rate": round(doc_matches / total_docs, 4) if total_docs else 0.0,
                "doc_exact_match_wilson95": [ci_lo, ci_hi],
                "leaf_strict_precision": leaf_strict_p,
                "leaf_strict_recall": leaf_strict_r,
                "leaf_strict_f1": leaf_strict_f1,
                "leaf_norm_precision": leaf_norm_p,
                "leaf_norm_recall": leaf_norm_r,
                "leaf_norm_f1": leaf_norm_f1,
                "field_exact_match_rate": round(matched_f / total_f, 4) if total_f else 0.0,
                "evidence_validity_rate": round(valid_ev / total_ev, 4) if total_ev else 0.0,
                "evidence_e2e_rate": round(valid_ev / e2e_ev_denom, 4) if e2e_ev_denom else 0.0,
                "illegal_present_fields": illegal_ev,
                "auto_approved_count": auto_approved,
                "false_auto_approval_count": false_auto,
                "false_auto_approval_rate": round(false_auto / total_docs, 4) if total_docs else 0.0,
                "avg_duration_ms": avg_all_ms,
                "avg_completed_duration_ms": avg_completed_ms,
                "avg_prompt_tokens": round(sum(pt_vals) / len(pt_vals), 1) if pt_vals else None,
                "avg_completion_tokens": round(sum(ct_vals) / len(ct_vals), 1) if ct_vals else None,
            }
        )

    return {
        "generated_at_utc": datetime.now(timezone.utc).isoformat(),
        "profiles_evaluated": profiles,
        "total_benchmark_samples": total_samples,
        "results": rows,
        "sample_details": sample_details,
    }


def evaluate_benchmark(
    samples: list[dict[str, Any]],
    profiles: list[str],
    executor: Callable[[str, str, str], dict[str, Any]],
    schema_spec_map: Optional[dict[str, tuple[set[str], dict[str, set[str]]]]] = None,
    on_profile_finish: Optional[Callable[[str, Optional[str]], None]] = None,
) -> dict[str, Any]:
    """
    Runs all samples across all profiles using the provided stateless dryRun executor
    and aggregates per-(target_schema, profile_id) evaluation metrics + per-sample details.
    """
    buckets: dict[tuple[str, str], list[dict[str, Any]]] = defaultdict(list)
    sample_details: list[dict[str, Any]] = []

    for profile_id in profiles:
        last_model_name: Optional[str] = None
        for sample in samples:
            sample_id = sample["sample_id"]
            schema = sample["target_schema"]
            truth_json = next(
                (m["content"] for m in sample.get("messages", []) if m.get("role") == "assistant"),
                None,
            )
            if not truth_json:
                continue

            exec_result = executor(sample_id, schema, profile_id)
            output_raw = exec_result.get("outputJson")
            output_obj = json.loads(output_raw) if isinstance(output_raw, str) and output_raw else {}

            pred_draft = output_obj.get("draftJson")
            completed = _parse_json_safe(pred_draft) is not None
            validation = output_obj.get("validation") or {}
            issues = validation.get("issues") or []
            is_auto_approvable = bool(validation.get("isAutoApprovable", False))

            is_doc_match, matched_fields, total_fields = compare_extraction_json(pred_draft, truth_json)
            leaf_strict = compare_leaf_cells(pred_draft, truth_json, numeric_norm=False)
            leaf_norm = compare_leaf_cells(pred_draft, truth_json, numeric_norm=True)

            allowed_schema = (schema_spec_map or {}).get(schema) or _infer_allowed_schema_keys(truth_json)
            valid_paths, illegal_paths = count_present_fields(pred_draft, allowed_schema=allowed_schema)
            failed_ev_paths = {
                str(i.get("fieldPath", "")).lower()
                for i in issues
                if str(i.get("errorCode", "")).upper() in EVIDENCE_ERROR_CODES
            }
            valid_ev_fields = sum(1 for p in valid_paths if p.lower() not in failed_ev_paths)
            total_present = len(valid_paths) + len(illegal_paths)

            model_name = exec_result.get("resolvedModelName") or output_obj.get("modelName")
            if model_name:
                last_model_name = model_name

            rec = {
                "sample_id": sample_id,
                "target_schema": schema,
                "profile_id": profile_id,
                "success": bool(exec_result.get("success", False)),
                "completed": completed,
                "error_code": exec_result.get("errorCode") or output_obj.get("errorCode"),
                "doc_exact_match": is_doc_match,
                "matched_fields": matched_fields,
                "total_fields": total_fields,
                "leaf_strict_tp": leaf_strict["tp"],
                "leaf_strict_gt": leaf_strict["gt_present"],
                "leaf_strict_pred": leaf_strict["pred_present"],
                "leaf_strict_f1": leaf_strict["f1"],
                "leaf_norm_tp": leaf_norm["tp"],
                "leaf_norm_gt": leaf_norm["gt_present"],
                "leaf_norm_pred": leaf_norm["pred_present"],
                "leaf_norm_f1": leaf_norm["f1"],
                "present_fields": total_present,
                "illegal_present_fields": len(illegal_paths),
                "valid_evidence_fields": valid_ev_fields,
                "is_auto_approvable": is_auto_approvable,
                "false_auto_approval": is_auto_approvable and not is_doc_match,
                "duration_ms": int(exec_result.get("durationMs") or output_obj.get("durationMs") or 0),
                "prompt_tokens": exec_result.get("promptTokens") or output_obj.get("promptTokens"),
                "completion_tokens": exec_result.get("completionTokens") or output_obj.get("completionTokens"),
                "inference_mode": exec_result.get("inferenceMode") or output_obj.get("inferenceMode"),
                "model_name": model_name,
            }
            buckets[(schema, profile_id)].append(rec)
            sample_details.append(
                {
                    **rec,
                    "truth_json": truth_json,
                    "predicted_draft_json": pred_draft,
                    "blocking_issue_count": _extract_blocking_count(validation),
                }
            )

        if on_profile_finish is not None:
            on_profile_finish(profile_id, last_model_name)

    return _aggregate_buckets(buckets, profiles, len(samples), sample_details)


def recompute_from_saved_report(
    saved_report: dict[str, Any],
    schema_spec_map: Optional[dict[str, tuple[set[str], dict[str, set[str]]]]] = None,
) -> dict[str, Any]:
    """
    Re-scores an existing saved benchmark JSON report using Round 3 leaf-level
    and schema-aware evidence metrics without re-calling the LLM API.
    Note: Exact per-issue evidence errors are approximated from the saved
    (valid_evidence_fields, present_fields) minus newly detected illegal keys.
    """
    profiles = saved_report.get("profiles_evaluated") or []
    old_details = saved_report.get("sample_details") or []
    buckets: dict[tuple[str, str], list[dict[str, Any]]] = defaultdict(list)
    new_details: list[dict[str, Any]] = []

    for d in old_details:
        schema = d["target_schema"]
        profile_id = d["profile_id"]
        truth_json = d.get("truth_json") or "{}"
        pred_draft = d.get("predicted_draft_json")
        completed = _parse_json_safe(pred_draft) is not None

        is_doc_match, matched_fields, total_fields = compare_extraction_json(pred_draft, truth_json)
        leaf_strict = compare_leaf_cells(pred_draft, truth_json, numeric_norm=False)
        leaf_norm = compare_leaf_cells(pred_draft, truth_json, numeric_norm=True)

        allowed_schema = (schema_spec_map or {}).get(schema) or _infer_allowed_schema_keys(truth_json)
        valid_paths, illegal_paths = count_present_fields(pred_draft, allowed_schema=allowed_schema)
        total_present = len(valid_paths) + len(illegal_paths)

        old_valid_ev = int(d.get("valid_evidence_fields") or 0)
        old_present = int(d.get("present_fields") or total_present)
        old_ev_errors = max(0, old_present - old_valid_ev)
        # Illegal keys can never be valid evidence; subtract original evidence errors from schema-valid keys
        recomputed_valid_ev = max(0, len(valid_paths) - old_ev_errors)

        rec = {
            "sample_id": d["sample_id"],
            "target_schema": schema,
            "profile_id": profile_id,
            "success": bool(d.get("success", False)),
            "completed": completed,
            "error_code": d.get("error_code"),
            "doc_exact_match": is_doc_match,
            "matched_fields": matched_fields,
            "total_fields": total_fields,
            "leaf_strict_tp": leaf_strict["tp"],
            "leaf_strict_gt": leaf_strict["gt_present"],
            "leaf_strict_pred": leaf_strict["pred_present"],
            "leaf_strict_f1": leaf_strict["f1"],
            "leaf_norm_tp": leaf_norm["tp"],
            "leaf_norm_gt": leaf_norm["gt_present"],
            "leaf_norm_pred": leaf_norm["pred_present"],
            "leaf_norm_f1": leaf_norm["f1"],
            "present_fields": total_present,
            "illegal_present_fields": len(illegal_paths),
            "valid_evidence_fields": recomputed_valid_ev,
            "is_auto_approvable": bool(d.get("is_auto_approvable", False)),
            "false_auto_approval": bool(d.get("is_auto_approvable", False)) and not is_doc_match,
            "duration_ms": int(d.get("duration_ms") or 0),
            "prompt_tokens": d.get("prompt_tokens"),
            "completion_tokens": d.get("completion_tokens"),
            "inference_mode": d.get("inference_mode"),
            "model_name": d.get("model_name"),
        }
        buckets[(schema, profile_id)].append(rec)
        new_details.append(
            {
                **rec,
                "truth_json": truth_json,
                "predicted_draft_json": pred_draft,
                "blocking_issue_count": int(d.get("blocking_issue_count") or 0),
            }
        )

    return _aggregate_buckets(
        buckets,
        profiles,
        int(saved_report.get("total_benchmark_samples") or len({d["sample_id"] for d in old_details})),
        new_details,
    )


def render_markdown_report(report: dict[str, Any]) -> str:
    lines = [
        "# Benchmark Evaluation Report",
        "",
        f"- **Generated (UTC):** `{report['generated_at_utc']}`",
        f"- **Benchmark Samples:** `{report['total_benchmark_samples']}`",
        f"- **Profiles Evaluated:** `{', '.join(report['profiles_evaluated'])}`",
        "",
        "| Target Schema | Model Profile | Mode | Completed | Leaf F1 (Norm) | Leaf P / R (Norm) | Leaf F1 (Strict) | Top-Key Match | Evidence Valid (Schema) | Evidence E2E | False Auto-Approve | Avg Completed Latency | Avg Prompt Tok |",
        "|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for r in report["results"]:
        pt = f"{r['avg_prompt_tokens']:.0f}" if r["avg_prompt_tokens"] is not None else "—"
        comp_s = f"{r['completed_count']}/{r['samples']}"
        comp_lat = f"{r['avg_completed_duration_ms']/1000:.1f}s" if r.get("avg_completed_duration_ms") else "—"
        pr_str = f"{r['leaf_norm_precision']*100:.1f}% / {r['leaf_norm_recall']*100:.1f}%"
        lines.append(
            f"| `{r['target_schema']}` | `{r['profile_id']}` | `{r.get('inference_mode') or '—'}` | "
            f"{comp_s} | **{r['leaf_norm_f1']*100:.1f}%** | {pr_str} | "
            f"{r['leaf_strict_f1']*100:.1f}% | {r['field_exact_match_rate']*100:.1f}% | "
            f"{r['evidence_validity_rate']*100:.1f}% | {r['evidence_e2e_rate']*100:.1f}% | "
            f"{r['false_auto_approval_rate']*100:.1f}% | {comp_lat} | {pt} |"
        )
    lines.append("")
    return "\n".join(lines)


def _md_escape(val: Any) -> str:
    if val is None or val == "":
        return "*(空)*"
    s = str(val).replace("\r", " ").replace("\n", " ").replace("|", "\\|").strip()
    return s if s else "*(空)*"


def _field_val(obj: Any) -> Optional[str]:
    if not isinstance(obj, dict):
        return None
    if str(obj.get("status") or "").upper() != "PRESENT":
        return None
    rv = obj.get("rawValue")
    return str(rv).strip() if rv is not None and str(rv).strip() != "" else None


def _parse_json_safe(raw: Optional[str]) -> Optional[dict[str, Any]]:
    if not raw:
        return None
    try:
        parsed = json.loads(raw)
        return parsed if isinstance(parsed, dict) else None
    except Exception:
        return None


def render_table_comparison_markdown(report: dict[str, Any]) -> str:
    """
    Renders a detailed per-document, 5-table side-by-side comparison Markdown report
    (Ground Truth vs every evaluated model profile).
    """
    profiles = report.get("profiles_evaluated", [])
    details = report.get("sample_details") or []

    by_doc: dict[str, dict[str, dict[str, Any]]] = defaultdict(dict)
    doc_order: list[str] = []
    for d in details:
        sid = d["sample_id"]
        if sid not in by_doc:
            doc_order.append(sid)
        by_doc[sid][d["profile_id"]] = d

    lines: list[str] = [
        "# Benchmark Per-Document 5-Table Output Comparison",
        "",
        f"- **Generated (UTC):** `{report['generated_at_utc']}`",
        f"- **Samples:** `{len(doc_order)}`",
        f"- **Profiles:** `{', '.join(profiles)}`",
        "",
        "## 1. Overall Summary",
        "",
    ]
    summary_lines = render_markdown_report(report).splitlines()
    table_start = next((i for i, l in enumerate(summary_lines) if l.startswith("| Target Schema")), 0)
    lines.extend(summary_lines[table_start:])
    lines.append("")

    # Per-document scoreboard (showing Leaf F1 Norm + Top-Key)
    lines.append("## 2. Per-Document Scoreboard")
    lines.append("")
    hdr = "| Doc ID | " + " | ".join(f"`{p}`" for p in profiles) + " |"
    sep = "|---|" + "|".join("---" for _ in profiles) + "|"
    lines.extend([hdr, sep])
    for sid in doc_order:
        cells = [f"`{sid}`"]
        for p in profiles:
            rec = by_doc[sid].get(p)
            if not rec:
                cells.append("—")
            elif not rec.get("completed"):
                cells.append(f"❌ `{rec.get('error_code') or 'NO_JSON'}` ({rec['duration_ms']/1000:.1f}s)")
            else:
                f1_pct = rec.get("leaf_norm_f1", 0.0) * 100.0
                mark = "✅" if rec["doc_exact_match"] else "⚠️"
                cells.append(
                    f"{mark} LeafF1 {f1_pct:.1f}% ({rec['leaf_norm_tp']}/{rec['leaf_norm_gt']} GT) · "
                    f"Top {rec['matched_fields']}/{rec['total_fields']} · {rec['duration_ms']/1000:.1f}s"
                )
        lines.append("| " + " | ".join(cells) + " |")
    lines.append("")

    # Detailed 5-table comparison per doc
    lines.append("## 3. Per-Document 5-Table Side-by-Side Comparison")
    lines.append("")
    group_labels = {
        "voyages": "POWER_AUTOMATE_DGREQUEST_VOYAGE",
        "containers": "POWER_AUTOMATE_DGREQUEST_CONTAINER",
        "goods": "POWER_AUTOMATE_DGREQUEST_GOODS",
        "segGroups": "POWER_AUTOMATE_DGREQUEST_SEGGROUP",
    }

    for sid in doc_order:
        first_rec = next(iter(by_doc[sid].values()))
        truth = _parse_json_safe(first_rec.get("truth_json")) or {}
        preds = {p: _parse_json_safe((by_doc[sid].get(p) or {}).get("predicted_draft_json")) for p in profiles}

        lines.append(f"### `{sid}`")
        lines.append("")

        scalar_keys = [
            k for k, v in truth.items()
            if k not in {"schema", "schemaVersion"} and not (isinstance(v, dict) and "items" in v)
        ]
        if scalar_keys:
            lines.append("#### `POWER_AUTOMATE_DGREQUEST_HEADER`")
            lines.append("| Field | Ground Truth (GT) | " + " | ".join(f"`{p}`" for p in profiles) + " |")
            lines.append("|---|---|" + "|".join("---" for _ in profiles) + "|")
            for k in scalar_keys:
                gt_v = _field_val(truth.get(k))
                row_cells = [f"`{k}`", _md_escape(gt_v)]
                for p in profiles:
                    pr = preds.get(p)
                    if pr is None:
                        row_cells.append("❌ *(無合法 JSON)*")
                    else:
                        pv = _field_val(pr.get(k))
                        ok = _norm_text_numeric(pv) == _norm_text_numeric(gt_v)
                        prefix = "" if ok else "❌ "
                        row_cells.append(prefix + _md_escape(pv))
                lines.append("| " + " | ".join(row_cells) + " |")
            lines.append("")

        group_keys = [
            k for k, v in truth.items()
            if isinstance(v, dict) and isinstance(v.get("items"), list)
        ]
        for gk in group_keys:
            gt_items = (truth.get(gk) or {}).get("items") or []
            all_pred_items = {
                p: ((preds[p].get(gk) or {}).get("items") if isinstance(preds.get(p), dict) and isinstance(preds[p].get(gk), dict) else None)
                for p in profiles
            }
            max_rows = max(
                [len(gt_items)] + [len(v) for v in all_pred_items.values() if isinstance(v, list)]
            )
            title = group_labels.get(gk, gk.upper())
            row_counts_str = f"GT={len(gt_items)}" + "".join(
                f", `{p}`={len(all_pred_items[p]) if isinstance(all_pred_items[p], list) else 'ERR'}"
                for p in profiles
            )
            lines.append(f"#### `{title}` ({row_counts_str})")
            if max_rows == 0:
                lines.append("*(所有版本皆為 0 筆 — 完全一致)*")
                lines.append("")
                continue

            sub_keys: list[str] = []
            for src_list in [gt_items] + [v for v in all_pred_items.values() if isinstance(v, list)]:
                for item in src_list:
                    if isinstance(item, dict):
                        for sk in item.keys():
                            if sk not in sub_keys:
                                sub_keys.append(sk)

            lines.append("| Row / Field | Ground Truth (GT) | " + " | ".join(f"`{p}`" for p in profiles) + " |")
            lines.append("|---|---|" + "|".join("---" for _ in profiles) + "|")
            for r_idx in range(max_rows):
                gt_row = gt_items[r_idx] if r_idx < len(gt_items) and isinstance(gt_items[r_idx], dict) else {}
                for sk in sub_keys:
                    gt_v = _field_val(gt_row.get(sk))
                    pred_vals = {}
                    any_non_null = gt_v is not None
                    for p in profiles:
                        plist = all_pred_items[p]
                        if isinstance(plist, list) and r_idx < len(plist) and isinstance(plist[r_idx], dict):
                            pv = _field_val(plist[r_idx].get(sk))
                        else:
                            pv = None
                        pred_vals[p] = pv
                        if pv is not None:
                            any_non_null = True
                    if not any_non_null:
                        continue
                    row_cells = [f"#{r_idx+1} `{sk}`", _md_escape(gt_v)]
                    for p in profiles:
                        if preds.get(p) is None:
                            row_cells.append("❌ *(無合法 JSON)*")
                        else:
                            pv = pred_vals[p]
                            ok = _norm_text_numeric(pv) == _norm_text_numeric(gt_v)
                            prefix = "" if ok else "❌ "
                            row_cells.append(prefix + _md_escape(pv))
                    lines.append("| " + " | ".join(row_cells) + " |")
            lines.append("")

    return "\n".join(lines)


def load_jsonl(path: str | Path) -> list[dict[str, Any]]:
    records: list[dict[str, Any]] = []
    with Path(path).open("r", encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if line:
                records.append(json.loads(line))
    return records


def main(argv: Optional[list[str]] = None) -> int:
    parser = argparse.ArgumentParser(description="Run Locked Benchmark across Model Registry profiles (dryRun=true)")
    parser.add_argument("--benchmark", default=None, help="Path to locked benchmark JSONL file")
    parser.add_argument("--recompute", default=None, help="Offline recompute from an existing benchmark report JSON")
    parser.add_argument("--spec-json", default=None, help="Optional spec.json path for strict schema-key evidence checks")
    parser.add_argument("--api-url", default="http://127.0.0.1:5106", help="Running Backend API base URL")
    parser.add_argument("--profiles", default=None, help="Comma-separated Model Registry profile IDs")
    parser.add_argument("--unload-ollama-url", default=None, help="Optional Ollama base URL to release VRAM between profiles")
    parser.add_argument("--unload-hf-url", default=None, help="Optional local HF server base URL to release VRAM between profiles")
    parser.add_argument("--output-dir", default="training/reports", help="Directory for JSON and Markdown reports")
    parser.add_argument("--report-name", default="benchmark_report", help="Base filename for output reports")
    args = parser.parse_args(argv)

    schema_spec_map: dict[str, tuple[set[str], dict[str, set[str]]]] = {}
    if args.spec_json:
        loaded = load_schema_allowed_keys(args.spec_json)
        if loaded is not None:
            spec_obj = json.loads(Path(args.spec_json).read_text(encoding="utf-8"))
            schema_spec_map[spec_obj["targetSchema"]] = loaded

    if args.recompute:
        saved = json.loads(Path(args.recompute).read_text(encoding="utf-8"))
        report = recompute_from_saved_report(saved, schema_spec_map=schema_spec_map)
    else:
        if not args.benchmark or not args.profiles:
            parser.error("--benchmark and --profiles are required unless --recompute is specified.")
        samples = load_jsonl(args.benchmark)
        profiles = [p.strip() for p in args.profiles.split(",") if p.strip()]

        def _vram_handoff(_prof: str, model_name: Optional[str]) -> None:
            if args.unload_ollama_url and model_name:
                unload_ollama_model(args.unload_ollama_url, model_name)
            if args.unload_hf_url:
                unload_hf_server(args.unload_hf_url)

        report = evaluate_benchmark(
            samples=samples,
            profiles=profiles,
            executor=lambda doc_id, schema, prof: invoke_dry_run_api(args.api_url, doc_id, schema, prof),
            schema_spec_map=schema_spec_map,
            on_profile_finish=_vram_handoff if (args.unload_ollama_url or args.unload_hf_url) else None,
        )

    out_dir = Path(args.output_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    json_path = out_dir / f"{args.report_name}.json"
    md_path = out_dir / f"{args.report_name}.md"
    tables_path = out_dir / f"{args.report_name}_tables.md"

    json_path.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    md_path.write_text(render_markdown_report(report), encoding="utf-8")
    tables_path.write_text(render_table_comparison_markdown(report), encoding="utf-8")

    print(f"Benchmark complete -> {md_path}, {tables_path} & {json_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
