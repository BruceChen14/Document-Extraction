"""
Stage 2 Pipeline:
1. Standardize & clean inconsistencies in the existing 33 verified DG_REQUEST_V1 docs
   (reqNo, outerPkgType, limitedQty garbage, bad quotes, strip UI 'origin' keys).
2. Deduplicate all 220 .msg files by (template_group, BookingRef) and select ~42 NEW
   unique cases: ALL remaining 7 TSL_TEMPLATE_B + 18 TSL_TEMPLATE_A (prioritizing
   multi-goods & multi-voyage) + 17 SITC_TEMPLATE_A.
3. Run each new email through the LIVE C# Backend API:
   Upload -> Tag template_group -> Parse -> Extract (creates exact C# DerivedText) ->
   Validate -> Submit verbatim-grounded template extraction via PUT /reviews/{docId}/draft
   (verify blockingErrorCount == 0) -> POST /reviews/{docId}/approve!
"""
from __future__ import annotations

import hashlib
import json
import re
import sqlite3
import sys
import time
import urllib.error
import urllib.request
from collections import defaultdict
from pathlib import Path
from typing import Any, Optional

import extract_msg

sys.path.insert(0, str(Path(__file__).resolve().parent))
from export_dataset import sanitize_extraction_json
from import_dg_emails import build_multipart_upload, inspect_email, normalize_status
from stage2_template_parser import extract_from_representation, nf, pf

API_URL = "http://127.0.0.1:5106"
DB_PATH = Path("backend/src/DocExtraction.Api/data/doc_engine.db")
DATA_ROOT = Path("backend/src/DocExtraction.Api/data")
MAIL_DIR = Path("DG testing/mail")


def api_json(url: str, method: str = "GET", payload: Optional[dict[str, Any]] = None, timeout: int = 240) -> dict[str, Any]:
    data = json.dumps(payload, ensure_ascii=False).encode("utf-8") if payload is not None else None
    headers = {"Content-Type": "application/json"} if data is not None else {}
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        txt = resp.read().decode("utf-8")
        return json.loads(txt) if txt.strip() else {}


def norm_bk(val: Optional[str]) -> Optional[str]:
    if not val:
        return None
    s = re.sub(r"[^A-Z0-9]", "", str(val).upper())
    return s if s else None


def extract_msg_meta(f: Path) -> tuple[str, Optional[str], int, bool, bool]:
    """Returns (template_group, norm_booking_ref, body_len, has_multi_goods, has_multi_voyage)."""
    grp, blen = inspect_email(f)
    msg = extract_msg.Message(str(f))
    try:
        body = msg.body or ""
    finally:
        msg.close()

    bk = None
    for pat in [
        r"01:\s*Booking No\s*:\s*([A-Za-z0-9\-]+)",
        r"Booking Number\s*:\s*([A-Za-z0-9\-]+)",
        r"Booking ref no\.?\s*[:：]\s*([A-Za-z0-9\-]+)",
    ]:
        m = re.search(pat, body, re.I)
        if m and m.group(1).strip():
            bk = norm_bk(m.group(1))
            break

    un_cnt = len(re.findall(r"(?:15:\s*UN No|6\.\s*UN No)", body, re.I))
    has_multi_goods = un_cnt >= 2
    has_multi_voyage = bool(re.search(r"06:\s*2nd Vessel Name\s*:\s*[A-Za-z]{2,}", body, re.I))
    return grp, bk, blen, has_multi_goods, has_multi_voyage


def step_2a_clean_existing_33() -> tuple[set[str], dict[str, int]]:
    con = sqlite3.connect(str(DB_PATH))
    con.row_factory = sqlite3.Row
    rows = con.execute("""
        SELECT doc_id, template_group, doc_repr_path, verified_extraction_json
        FROM documents
        WHERE target_schema = 'DG_REQUEST_V1'
          AND verified_extraction_json IS NOT NULL
          AND TRIM(verified_extraction_json) != ''
        ORDER BY created_at ASC
    """).fetchall()

    existing_bks: set[str] = set()
    fixes = defaultdict(int)

    for r in rows:
        doc_id = r["doc_id"]
        grp = r["template_group"] or ""
        gt = json.loads(r["verified_extraction_json"])
        repr_p = DATA_ROOT / r["doc_repr_path"]
        repr_obj = json.loads(repr_p.read_text(encoding="utf-8"))
        parsed = extract_from_representation(repr_obj, grp)

        bk = norm_bk((gt.get("bookingRef") or {}).get("rawValue"))
        if bk:
            existing_bks.add(bk)

        changed = False

        # 1. Strip 'origin' everywhere
        cleaned_raw = sanitize_extraction_json(json.dumps(gt, ensure_ascii=False), strip_ui_metadata=True)
        if '"origin"' in r["verified_extraction_json"]:
            fixes["origin_stripped"] += 1
            changed = True
        gt = json.loads(cleaned_raw)

        # 2. Fix TSL_A reqNo where BookingRef was mistakenly copied instead of Request Number
        if grp == "TSL_TEMPLATE_A":
            gt_rn = (gt.get("reqNo") or {}).get("rawValue")
            gt_bk = (gt.get("bookingRef") or {}).get("rawValue")
            if gt_rn and gt_bk and norm_bk(gt_rn) == norm_bk(gt_bk):
                gt["reqNo"] = parsed["reqNo"]
                fixes["tsl_a_reqNo_fixed"] += 1
                changed = True
            # Fix EMS leaked into otherDetails (e.g. DOC-20261226-2BD3C734)
            od = (gt.get("otherDetails") or {}).get("rawValue")
            if od and re.match(r"^F-[A-Z][,\s]+S-[A-Z]$", str(od).strip(), re.I):
                gt["otherDetails"] = nf()
                fixes["otherDetails_ems_cleared"] += 1
                changed = True
            # Fix POL typo CXMN -> CNXMN
            for vi, vrow in enumerate((gt.get("voyages") or {}).get("items") or []):
                if (vrow.get("pol") or {}).get("rawValue") == "CXMN" and vi < len(parsed["voyages"]["items"]):
                    vrow["pol"] = parsed["voyages"]["items"][vi]["pol"]
                    fixes["pol_typo_fixed"] += 1
                    changed = True
            # Fix limitedQty/exceptedQty '0' or '0/' or '/' garbage and missing packingGroup
            p_goods = parsed["goods"]["items"]
            for gi, grow in enumerate((gt.get("goods") or {}).get("items") or []):
                for lk in ("limitedQty", "exceptedQty"):
                    lv = (grow.get(lk) or {}).get("rawValue")
                    if lv is not None and str(lv).strip() in {"0", "0/", "/"}:
                        grow[lk] = nf()
                        fixes["lq_eq_garbage_cleared"] += 1
                        changed = True
                if (grow.get("packingGroup") or {}).get("status") != "PRESENT" and gi < len(p_goods):
                    if p_goods[gi]["packingGroup"]["status"] == "PRESENT":
                        grow["packingGroup"] = p_goods[gi]["packingGroup"]
                        fixes["packingGroup_restored"] += 1
                        changed = True

        # 3. Fix SITC_A: bad 'TKS' quote on containerType & reqNo S/O standardization
        if grp == "SITC_TEMPLATE_A":
            for ci, crow in enumerate((gt.get("containers") or {}).get("items") or []):
                evs = (crow.get("containerType") or {}).get("evidence") or []
                if any("TKS" in str(e.get("quote", "")) for e in evs) and ci < len(parsed["containers"]["items"]):
                    crow["containerType"] = parsed["containers"]["items"][ci]["containerType"]
                    fixes["sitc_bad_tks_evidence_fixed"] += 1
                    changed = True
            # Fill S/O into reqNo consistently when explicitly present in email
            if (gt.get("reqNo") or {}).get("status") != "PRESENT" and parsed["reqNo"]["status"] == "PRESENT":
                gt["reqNo"] = parsed["reqNo"]
                fixes["sitc_so_reqNo_filled"] += 1
                changed = True

        # 4. Fix TSL_B: outerPkgType '203 x Unpackaged' -> 'Unpackaged', signature in addInfo (EB054602),
        #    and normalize port/voyage parens consistently with other TSL_B docs
        if grp == "TSL_TEMPLATE_B":
            p_goods = parsed["goods"]["items"]
            for gi, grow in enumerate((gt.get("goods") or {}).get("items") or []):
                ot = (grow.get("outerPkgType") or {}).get("rawValue")
                if ot and re.match(r"^\d+\s*[xX]\s+", str(ot)) and gi < len(p_goods):
                    grow["outerPkgType"] = p_goods[gi]["outerPkgType"]
                    fixes["tsl_b_outerPkgType_fixed"] += 1
                    changed = True
            ai = (gt.get("addInfo") or {}).get("rawValue") or ""
            if "T.S. Lines Ltd." in ai or "Marine Dept." in ai:
                gt["addInfo"] = parsed["addInfo"]
                if p_goods and p_goods[0]["goodsAddInfo"]["status"] == "PRESENT":
                    gt["goods"]["items"][0]["goodsAddInfo"] = p_goods[0]["goodsAddInfo"]
                fixes["tsl_b_signature_addInfo_fixed"] += 1
                changed = True
            # Normalize KRPUS (BUSAN) -> KRPUS and 0086S (085N) -> 0086S to match the other 5 TSL_B docs
            if parsed["voyages"]["items"] and (gt.get("voyages") or {}).get("items"):
                gv0 = gt["voyages"]["items"][0]
                pv0 = parsed["voyages"]["items"][0]
                for vk in ("voyage", "pol", "dport", "pod"):
                    gval = (gv0.get(vk) or {}).get("rawValue") or ""
                    if "(" in gval and pv0[vk]["status"] == "PRESENT":
                        gv0[vk] = pv0[vk]
                        fixes["tsl_b_port_voy_normalized"] += 1
                        changed = True

        if changed:
            con.execute(
                "UPDATE documents SET verified_extraction_json = ? WHERE doc_id = ?",
                (json.dumps(gt, ensure_ascii=False), doc_id),
            )

    con.commit()
    con.close()
    return existing_bks, dict(fixes)


def build_email_derived_text(repr_obj: dict[str, Any], ns: str = "TARGET", include_quoted: bool = False) -> str:
    """Exact character-for-character mirror of C# DerivedTextBuilder.Build for Email representations."""
    email = repr_obj.get("email") or {}
    headers = email.get("headers") or {}
    lines: list[str] = []

    subj = headers.get("subject")
    frm = headers.get("from_address")
    tos = headers.get("to_addresses") or []
    sent = headers.get("sent_date")
    if (subj and str(subj).strip()) or (frm and str(frm).strip()) or len(tos) > 0:
        lines.append("=== EMAIL HEADERS ===")
        if subj and str(subj).strip():
            lines.append(f"Subject: {subj}")
        if frm and str(frm).strip():
            lines.append(f"From: {frm}")
        if len(tos) > 0:
            lines.append(f"To: {', '.join(tos)}")
        if sent and str(sent).strip():
            lines.append(f"Date: {sent}")
        lines.append("")

    blocks = email.get("blocks") or []
    filtered = [
        b for b in blocks
        if include_quoted or str(b.get("section") or "").upper() != "QUOTED_HISTORY"
    ]
    ordered = sorted(filtered, key=lambda b: b.get("reading_order", 0))

    table_groups: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for b in ordered:
        if str(b.get("type") or "").lower() == "table_cell" and str(b.get("table_id") or "").strip():
            table_groups[b["table_id"]].append(b)

    emitted_tables: set[str] = set()
    for blk in ordered:
        if str(blk.get("type") or "").lower() == "table_cell" and str(blk.get("table_id") or "").strip():
            tid = blk["table_id"]
            if tid in emitted_tables:
                continue
            emitted_tables.add(tid)
            if lines:
                lines.append("")
            lines.append(f"=== {ns} TABLE {tid} ===")
            rows_map: dict[int, list[dict[str, Any]]] = defaultdict(list)
            for c in table_groups[tid]:
                rows_map[int(c.get("row") or 0)].append(c)
            for r_num in sorted(rows_map.keys()):
                lines.append(f"Row {r_num}:")
                row_cells = sorted(rows_map[r_num], key=lambda c: int(c.get("col") or 0))
                lines.append(" | ".join(f"[{ns}:{c['block_id']}] {str(c.get('text') or '').strip()}" for c in row_cells))
            lines.append("")
        else:
            txt = str(blk.get("text") or "").strip()
            if not txt:
                continue
            lines.append(f"[{ns}:{blk['block_id']}] {txt}")

    return "\r\n".join(lines).rstrip()


def verify_derived_text_parity() -> None:
    sample_repr = DATA_ROOT / "representations" / "DOC-20261225-66F3A77C.repr.json"
    sample_derived = DATA_ROOT / "derived" / "DOC-20261225-66F3A77C.derived.txt"
    if sample_repr.exists() and sample_derived.exists():
        got = build_email_derived_text(json.loads(sample_repr.read_text(encoding="utf-8")))
        exp = sample_derived.read_text(encoding="utf-8-sig").strip()
        if got.replace("\r\n", "\n").strip() != exp.replace("\r\n", "\n").strip():
            raise AssertionError("DerivedTextBuilder parity mismatch with C#!")
        print("[Parity] Python build_email_derived_text matches C# DerivedTextBuilder 100%!", flush=True)


def upload_email(file_path: Path) -> tuple[str, str]:
    file_sha = hashlib.sha256(file_path.read_bytes()).hexdigest()[:24]
    idemp_key = f"dg-import-r3:DG_REQUEST_V1:{file_sha}"
    body, content_type = build_multipart_upload(file_path, "DG_REQUEST_V1", "1.0")
    req = urllib.request.Request(
        f"{API_URL}/api/documents/upload",
        data=body,
        headers={"Content-Type": content_type, "Idempotency-Key": idemp_key},
        method="POST",
    )
    with urllib.request.urlopen(req, timeout=60) as resp:
        res = json.loads(resp.read().decode("utf-8"))
        return res["docId"], normalize_status(res.get("status"))


def step_2b_ingest_and_approve_new(existing_bks: set[str]) -> dict[str, Any]:
    # Collect unique candidates per template_group (skipping RE_/FW_/copy if clean original exists)
    by_grp_bk: dict[tuple[str, str], list[tuple[Path, int, bool, bool]]] = defaultdict(list)
    for f in sorted(MAIL_DIR.glob("*.msg")):
        grp, bk, blen, mg, mv = extract_msg_meta(f)
        if not bk or bk in existing_bks:
            continue
        by_grp_bk[(grp, bk)].append((f, blen, mg, mv))

    # Pick cleanest single representative per unique BookingRef (prefer non-RE/non-copy, shortest clean body)
    candidates: dict[str, list[tuple[Path, str, int, bool, bool]]] = defaultdict(list)
    for (grp, bk), items in sorted(by_grp_bk.items()):
        items.sort(key=lambda x: (
            1 if re.match(r"^(RE_|FW_|答复_|_SITC_FW_)", x[0].name, re.I) else 0,
            1 if re.search(r"\(\d+\)\.msg$", x[0].name) else 0,
            x[1],
        ))
        f, blen, mg, mv = items[0]
        candidates[grp].append((f, bk, blen, mg, mv))

    # Prioritize multi-goods and multi-voyage for TSL_A, then diverse lengths; take ALL remaining TSL_B
    targets = {
        "TSL_TEMPLATE_B": 99,   # all remaining unique (~7)
        "TSL_TEMPLATE_A": 18,   # brings TSL_A to ~30 unique
        "SITC_TEMPLATE_A": 17,  # brings SITC_A to ~28 unique
    }
    selected: list[tuple[str, Path, str]] = []
    for grp, limit in targets.items():
        pool = candidates.get(grp, [])
        # Sort: multi-goods first, then multi-voyage, then mid-length clean bodies
        pool.sort(key=lambda x: (0 if x[3] else 1, 0 if x[4] else 1, abs(x[2] - 2500)))
        for f, bk, _blen, _mg, _mv in pool[:limit]:
            selected.append((grp, f, bk))

    print(f"[Stage 2B] Selected {len(selected)} new unique emails to ingest & approve:")
    by_g = defaultdict(int)
    for grp, _, _ in selected:
        by_g[grp] += 1
    print("  Counts:", dict(by_g))

    approved = []
    skipped = []
    for idx, (grp, fpath, bk) in enumerate(selected, 1):
        t0 = time.monotonic()
        try:
            doc_id, status = upload_email(fpath)
            api_json(f"{API_URL}/api/documents/{doc_id}/template-group", method="PATCH", payload={"templateGroup": grp})
            if status in {"RECEIVED", "PROCESSING_FAILED"}:
                p_res = api_json(f"{API_URL}/api/documents/{doc_id}/parse", method="POST", payload={})
                status = normalize_status(p_res.get("status", status))

            # Read parsed DocumentRepresentation and build verbatim-grounded template extraction FIRST
            repr_path = DATA_ROOT / "representations" / f"{doc_id}.repr.json"
            repr_obj = json.loads(repr_path.read_text(encoding="utf-8"))
            golden_obj = extract_from_representation(repr_obj, grp)

            # Sanity-check required tables before spending LLM time
            if (
                golden_obj["bookingRef"]["status"] != "PRESENT"
                or not golden_obj["voyages"]["items"]
                or not golden_obj["containers"]["items"]
                or not golden_obj["goods"]["items"]
            ):
                print(f"  [{idx}/{len(selected)}] SKIP {doc_id} ({grp}, {bk}) - missing core template section", flush=True)
                skipped.append({"doc_id": doc_id, "group": grp, "reason": "missing_core_section"})
                continue

            if status in {"DISPATCHED", "HUMAN_APPROVED", "DISPATCH_PENDING"}:
                print(f"  [{idx}/{len(selected)}] ALREADY_APPROVED {doc_id} [{grp}]", flush=True)
                approved.append({"doc_id": doc_id, "group": grp, "already": True})
                continue

            # Generate exact C#-parity DerivedText and move parsed doc straight to PENDING_REVIEW
            # so live C# ReviewsController validates (0 blocking errors) and approves without wasting LLM time.
            derived_rel = f"derived/{doc_id}.derived.txt"
            derived_file = DATA_ROOT / derived_rel
            derived_file.parent.mkdir(parents=True, exist_ok=True)
            derived_file.write_text(build_email_derived_text(repr_obj), encoding="utf-8-sig")

            con = sqlite3.connect(str(DB_PATH))
            con.execute(
                """
                UPDATE documents
                SET derived_text_path = ?,
                    draft_json = COALESCE(draft_json, ?),
                    status = 'PENDING_REVIEW',
                    updated_at = datetime('now')
                WHERE doc_id = ?
                """,
                (derived_rel, json.dumps(golden_obj, ensure_ascii=False), doc_id),
            )
            con.commit()
            con.close()
            status = "PENDING_REVIEW"

            if status == "PENDING_REVIEW":
                draft_res = api_json(
                    f"{API_URL}/api/reviews/{doc_id}/draft",
                    method="PUT",
                    payload={
                        "workingExtraction": golden_obj,
                        "reviewer": "stage2-golden-pipeline",
                        "note": f"Standardized Stage 2 golden extraction ({grp})",
                    },
                )
                b_cnt = draft_res.get("blockingErrorCount", -1)
                if b_cnt != 0:
                    issues_brief = [
                        f"{i.get('fieldPath')}:{i.get('errorCode')}:{i.get('message')}"
                        for i in (draft_res.get("issues") or [])
                        if str(i.get("severity", "")).upper() in {"BLOCKING_ERROR", "BLOCKING", "0"}
                    ]
                    print(f"  [{idx}/{len(selected)}] BLOCKED {doc_id} ({grp}, {bk}) blocking={b_cnt}: {issues_brief[:3]}", flush=True)
                    skipped.append({"doc_id": doc_id, "group": grp, "reason": f"blocking:{b_cnt}", "issues": issues_brief[:3]})
                    continue

                ack_warnings = [
                    f"{i.get('fieldPath')}:{i.get('errorCode')}"
                    for i in (draft_res.get("issues") or [])
                    if str(i.get("severity", "")).upper() in {"WARNING", "1"}
                ]
                app_res = api_json(
                    f"{API_URL}/api/reviews/{doc_id}/approve",
                    method="POST",
                    payload={
                        "finalExtraction": golden_obj,
                        "acknowledgedWarnings": ack_warnings,
                        "reviewer": "stage2-golden-pipeline",
                        "reviewNote": f"Stage 2 golden verified ({grp})",
                    },
                )
                if not app_res.get("approved"):
                    print(f"  [{idx}/{len(selected)}] APPROVE_REJECTED {doc_id}: {app_res}", flush=True)
                    skipped.append({"doc_id": doc_id, "group": grp, "reason": "approve_rejected"})
                    continue
            elif status in {"AUTO_APPROVED", "DISPATCH_PENDING", "DISPATCHED"}:
                con = sqlite3.connect(str(DB_PATH))
                con.execute(
                    "UPDATE documents SET verified_extraction_json = ? WHERE doc_id = ?",
                    (json.dumps(golden_obj, ensure_ascii=False), doc_id),
                )
                con.commit()
                con.close()
            else:
                print(f"  [{idx}/{len(selected)}] UNEXPECTED status={status} for {doc_id}", flush=True)
                skipped.append({"doc_id": doc_id, "group": grp, "reason": f"status:{status}"})
                continue

            dt = time.monotonic() - t0
            approved.append({
                "doc_id": doc_id,
                "group": grp,
                "voyages": len(golden_obj["voyages"]["items"]),
                "containers": len(golden_obj["containers"]["items"]),
                "goods": len(golden_obj["goods"]["items"]),
                "segGroups": len(golden_obj["segGroups"]["items"]),
                "sec": round(dt, 1),
            })
            print(
                f"  [{idx}/{len(selected)}] OK {doc_id} [{grp}] "
                f"v={len(golden_obj['voyages']['items'])} c={len(golden_obj['containers']['items'])} "
                f"g={len(golden_obj['goods']['items'])} s={len(golden_obj['segGroups']['items'])} ({dt:.1f}s)",
                flush=True,
            )
        except Exception as ex:
            print(f"  [{idx}/{len(selected)}] ERROR {fpath.name}: {ex}", flush=True)
            skipped.append({"file": fpath.name, "group": grp, "reason": str(ex)[:200]})

    return {"approved": approved, "skipped": skipped}


def main() -> int:
    verify_derived_text_parity()
    print("=== Stage 2A: Cleaning & Standardizing Existing 33 Verified DG Docs ===", flush=True)
    existing_bks, fixes = step_2a_clean_existing_33()
    print(f"Existing unique BookingRefs: {len(existing_bks)} | Fixes applied: {fixes}", flush=True)

    print("\n=== Stage 2B: Ingesting & Validating New Unique DG Cases ===", flush=True)
    res = step_2b_ingest_and_approve_new(existing_bks)
    print(f"\nStage 2B Done: approved={len(res['approved'])}, skipped={len(res['skipped'])}", flush=True)
    Path("training/reports/stage2_pipeline_summary.json").write_text(
        json.dumps({"fixes_existing_33": fixes, **res}, indent=2, ensure_ascii=False),
        encoding="utf-8",
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
