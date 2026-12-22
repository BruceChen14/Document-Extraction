"""
V2-5 Locked Benchmark Evaluation Harness.

Evaluates one or more Model Registry profiles against a locked benchmark JSONL
by invoking POST /api/tasks/shipping.document.extract/execute with `dryRun: true`
(stateless — never mutates document status or enqueues Outbox messages).

Computes per-schema & per-profile metrics:
- Document Exact Match Rate + 95% Wilson CI
- Field Exact Match Rate
- Evidence Validity Rate
- False Auto-Approval Rate (core safety metric)
- Avg Duration (ms), Avg Prompt Tokens, Avg Completion Tokens

Generates both JSON and Markdown comparison reports under training/reports/.
"""
from __future__ import annotations

import argparse
import json
import math
import re
import urllib.request
from collections import defaultdict
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable, Optional

EVIDENCE_ERROR_CODES = {
    "INVALID_EVIDENCE_ID",
    "EVIDENCE_QUOTE_MISMATCH",
    "EVIDENCE_VALUE_MISMATCH",
    "MISSING_EVIDENCE",
}

MULTI_SPACE_RE = re.compile(r"\s+")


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


def _extract_field_signature(obj: Any) -> Any:
    """
    Canonical comparable signature of a raw extraction field or repeating child group,
    ignoring whitespace variations and JSON key ordering.
    """
    if not isinstance(obj, dict):
        return _norm_text(obj)

    if "items" in obj and isinstance(obj["items"], list):
        item_sigs = []
        for row in obj["items"]:
            if not isinstance(row, dict):
                continue
            row_sig = tuple(
                (k, _extract_field_signature(v))
                for k, v in sorted(row.items())
            )
            item_sigs.append(row_sig)
        return tuple(sorted(item_sigs))

    status = str(obj.get("status") or "").upper()
    raw_val = _norm_text(obj.get("rawValue")) if status == "PRESENT" else None
    return (status, raw_val)


def compare_extraction_json(predicted_json: Optional[str], truth_json: str) -> tuple[bool, int, int]:
    """
    Compare predicted draft JSON against ground-truth VerifiedExtractionJson.
    Returns (is_doc_exact_match, matched_fields, total_fields).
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


def count_present_fields(draft_json: Optional[str]) -> list[str]:
    if not draft_json:
        return []
    try:
        obj = json.loads(draft_json)
        if not isinstance(obj, dict):
            return []
    except json.JSONDecodeError:
        return []

    paths: list[str] = []
    for key, val in obj.items():
        if key in {"schema", "schemaVersion"} or not isinstance(val, dict):
            continue
        if "items" in val and isinstance(val["items"], list):
            for idx, item in enumerate(val["items"]):
                if not isinstance(item, dict):
                    continue
                for sub_k, sub_v in item.items():
                    if isinstance(sub_v, dict) and sub_v.get("status") == "PRESENT":
                        paths.append(f"{key}.items[{idx}].{sub_k}")
        elif val.get("status") == "PRESENT":
            paths.append(key)
    return paths


def invoke_dry_run_api(api_url: str, doc_id: str, target_schema: str, profile_id: str) -> dict[str, Any]:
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
    with urllib.request.urlopen(req, timeout=180) as resp:
        return json.loads(resp.read().decode("utf-8"))


def evaluate_benchmark(
    samples: list[dict[str, Any]],
    profiles: list[str],
    executor: Callable[[str, str, str], dict[str, Any]],
) -> dict[str, Any]:
    """
    Runs all samples across all profiles using the provided stateless dryRun executor
    and aggregates per-(target_schema, profile_id) evaluation metrics.
    """
    buckets: dict[tuple[str, str], list[dict[str, Any]]] = defaultdict(list)

    for profile_id in profiles:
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
            validation = output_obj.get("validation") or {}
            issues = validation.get("issues") or []
            is_auto_approvable = bool(validation.get("isAutoApprovable", False))

            is_doc_match, matched_fields, total_fields = compare_extraction_json(pred_draft, truth_json)

            present_paths = count_present_fields(pred_draft)
            failed_ev_paths = {
                str(i.get("fieldPath", "")).lower()
                for i in issues
                if str(i.get("errorCode", "")).upper() in EVIDENCE_ERROR_CODES
            }
            valid_ev_fields = sum(1 for p in present_paths if p.lower() not in failed_ev_paths)

            buckets[(schema, profile_id)].append(
                {
                    "sample_id": sample_id,
                    "success": bool(exec_result.get("success", False)),
                    "doc_exact_match": is_doc_match,
                    "matched_fields": matched_fields,
                    "total_fields": total_fields,
                    "present_fields": len(present_paths),
                    "valid_evidence_fields": valid_ev_fields,
                    "is_auto_approvable": is_auto_approvable,
                    "false_auto_approval": is_auto_approvable and not is_doc_match,
                    "duration_ms": int(exec_result.get("durationMs") or output_obj.get("durationMs") or 0),
                    "prompt_tokens": exec_result.get("promptTokens") or output_obj.get("promptTokens"),
                    "completion_tokens": exec_result.get("completionTokens") or output_obj.get("completionTokens"),
                    "inference_mode": exec_result.get("inferenceMode") or output_obj.get("inferenceMode"),
                    "model_name": exec_result.get("resolvedModelName") or output_obj.get("modelName"),
                }
            )

    rows: list[dict[str, Any]] = []
    for (schema, profile_id), items in sorted(buckets.items()):
        total_docs = len(items)
        doc_matches = sum(1 for x in items if x["doc_exact_match"])
        ci_lo, ci_hi = wilson_ci(doc_matches, total_docs)

        total_f = sum(x["total_fields"] for x in items)
        matched_f = sum(x["matched_fields"] for x in items)

        total_ev = sum(x["present_fields"] for x in items)
        valid_ev = sum(x["valid_evidence_fields"] for x in items)

        auto_approved = sum(1 for x in items if x["is_auto_approvable"])
        false_auto = sum(1 for x in items if x["false_auto_approval"])

        avg_ms = round(sum(x["duration_ms"] for x in items) / total_docs, 1) if total_docs else 0.0
        pt_vals = [x["prompt_tokens"] for x in items if x["prompt_tokens"] is not None]
        ct_vals = [x["completion_tokens"] for x in items if x["completion_tokens"] is not None]

        rows.append(
            {
                "target_schema": schema,
                "profile_id": profile_id,
                "model_name": items[0].get("model_name") if items else None,
                "inference_mode": items[0].get("inference_mode") if items else None,
                "samples": total_docs,
                "doc_exact_match_count": doc_matches,
                "doc_exact_match_rate": round(doc_matches / total_docs, 4) if total_docs else 0.0,
                "doc_exact_match_wilson95": [ci_lo, ci_hi],
                "field_exact_match_rate": round(matched_f / total_f, 4) if total_f else 0.0,
                "evidence_validity_rate": round(valid_ev / total_ev, 4) if total_ev else 0.0,
                "auto_approved_count": auto_approved,
                "false_auto_approval_count": false_auto,
                "false_auto_approval_rate": round(false_auto / total_docs, 4) if total_docs else 0.0,
                "avg_duration_ms": avg_ms,
                "avg_prompt_tokens": round(sum(pt_vals) / len(pt_vals), 1) if pt_vals else None,
                "avg_completion_tokens": round(sum(ct_vals) / len(ct_vals), 1) if ct_vals else None,
            }
        )

    return {
        "generated_at_utc": datetime.now(timezone.utc).isoformat(),
        "profiles_evaluated": profiles,
        "total_benchmark_samples": len(samples),
        "results": rows,
    }


def render_markdown_report(report: dict[str, Any]) -> str:
    lines = [
        "# Benchmark Evaluation Report",
        "",
        f"- **Generated (UTC):** `{report['generated_at_utc']}`",
        f"- **Benchmark Samples:** `{report['total_benchmark_samples']}`",
        f"- **Profiles Evaluated:** `{', '.join(report['profiles_evaluated'])}`",
        "",
        "| Target Schema | Model Profile | Mode | N | Doc Exact Match | 95% Wilson CI | Field Match | Evidence Valid | False Auto-Approve | Avg Latency (ms) | Avg Prompt Tok |",
        "|---|---|---|---:|---:|---|---:|---:|---:|---:|---:|",
    ]
    for r in report["results"]:
        lo, hi = r["doc_exact_match_wilson95"]
        pt = f"{r['avg_prompt_tokens']:.0f}" if r["avg_prompt_tokens"] is not None else "—"
        lines.append(
            f"| `{r['target_schema']}` | `{r['profile_id']}` | `{r.get('inference_mode') or '—'}` | "
            f"{r['samples']} | {r['doc_exact_match_rate']*100:.1f}% | [{lo*100:.1f}%, {hi*100:.1f}%] | "
            f"{r['field_exact_match_rate']*100:.1f}% | {r['evidence_validity_rate']*100:.1f}% | "
            f"{r['false_auto_approval_rate']*100:.1f}% | {r['avg_duration_ms']:.1f} | {pt} |"
        )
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
    parser.add_argument("--benchmark", required=True, help="Path to locked benchmark JSONL file")
    parser.add_argument("--api-url", default="http://127.0.0.1:5106", help="Running Backend API base URL")
    parser.add_argument("--profiles", required=True, help="Comma-separated Model Registry profile IDs")
    parser.add_argument("--output-dir", default="training/reports", help="Directory for JSON and Markdown reports")
    parser.add_argument("--report-name", default="benchmark_report", help="Base filename for output reports")
    args = parser.parse_args(argv)

    samples = load_jsonl(args.benchmark)
    profiles = [p.strip() for p in args.profiles.split(",") if p.strip()]

    report = evaluate_benchmark(
        samples=samples,
        profiles=profiles,
        executor=lambda doc_id, schema, prof: invoke_dry_run_api(args.api_url, doc_id, schema, prof),
    )

    out_dir = Path(args.output_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    json_path = out_dir / f"{args.report_name}.json"
    md_path = out_dir / f"{args.report_name}.md"

    json_path.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    md_path.write_text(render_markdown_report(report), encoding="utf-8")

    print(f"Benchmark complete -> {md_path} & {json_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
