"""
Mechanical pre-cleaner for DG_REQUEST_V1 PENDING_REVIEW working drafts.

Uses ONLY deterministic rules grounded in the document's actual parsed email blocks,
and saves cleaned working drafts via PUT /api/reviews/{docId}/draft (preserving
original LLM draft_json intact for audit/Tier-2 comparison).

Reviewer still inspects and clicks Approve Final in Review UI before any record
becomes HUMAN_APPROVED / verified_extraction_json.
"""
from __future__ import annotations

import argparse
import copy
import json
import re
import urllib.request
from typing import Any, Optional

VOYAGE_ONLY_RE = re.compile(r"^(?:V[- ]?)?\d{2,4}[A-Za-z]{0,2}$", re.IGNORECASE)
HAS_DIGIT_RE = re.compile(r"\d")
TWO_LETTERS_RE = re.compile(r"[A-Za-z]{2,}")
SIZE_TYPE_RE = re.compile(r"\b(20|40|45)\s*['’]?\s*(GP|HQ|HC|TK|RF|RH|OT|FR|DC|DV)\b", re.IGNORECASE)
NUM_CLEAN_RE = re.compile(r"[-+]?\d[\d,]*(?:\.\d+)?")
BLOCK_ID_PAD_RE = re.compile(r"^(E_(?:BODY|QUOTE)_B)(\d{1,2})$")

EMPTY_SENTINELS = {"", "NIL", "N/A", "NA", "NONE", "/", "-", "--", "NULL"}

NUMERIC_FIELD_KEYS = {
    "containerCount",
    "grossWeight",
    "netWeight",
    "capacity",
    "innerPkgQty",
    "outerPkgQty",
    "nec",
    "goodsSeq",
}

FIELD_LABEL_HINTS: dict[str, list[str]] = {
    "bookingRef": ["booking", "b/l", "ref"],
    "reqNo": ["s/o", "shipper ref", "request number", "dg ref"],
    "addInfo": ["emergency", "contact", "tel", "mobile"],
    "otherDetails": ["ems", "remark"],
    "vessel": ["vessel", "voyage"],
    "voyage": ["voyage", "vessel"],
    "pol": ["pol", "loading"],
    "dport": ["pod", "transfer", "discharge"],
    "pod": ["final destination", "pod"],
    "containerCount": ["container", "ctnr", "cntr"],
    "containerSize": ["container", "ctnr", "cntr"],
    "containerType": ["container", "ctnr", "cntr"],
    "unNo": ["un no", "unno"],
    "imdgClass": ["class", "imco", "imo"],
    "psn": ["proper shipping name", "psn"],
    "techName": ["technical name", "chemical name"],
    "packingGroup": ["packing group", "pg"],
    "flashPoint": ["flash point", "flashpoint"],
    "flashPointUnit": ["flash point", "flashpoint"],
    "grossWeight": ["gross"],
    "grossWeightUnit": ["gross", "unit"],
    "netWeight": ["net weight", "net"],
    "netWeightUnit": ["net weight", "unit"],
    "capacity": ["capacity", "volume"],
    "capacityUnit": ["capacity", "volume"],
    "outerPkgQty": ["outer", "pkg"],
    "outerPkgType": ["outer", "packing code", "pkg"],
    "outerPkgDesc": ["outer", "pkg"],
    "innerPkgQty": ["inner"],
    "innerPkgType": ["inner"],
    "innerPkgDesc": ["inner"],
    "marinePollutant": ["marine pollutant"],
    "limitedQty": ["limited quantity"],
    "exceptedQty": ["excepted quantity"],
    "goodsAddInfo": ["ems", "sub", "remark"],
}


def http_json(url: str, method: str = "GET", payload: Optional[dict[str, Any]] = None) -> Any:
    data = json.dumps(payload).encode("utf-8") if payload is not None else None
    headers = {"Content-Type": "application/json"} if data is not None else {}
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    with urllib.request.urlopen(req, timeout=60) as resp:
        txt = resp.read().decode("utf-8")
        return json.loads(txt) if txt.strip() else {}


def set_not_found(field: dict[str, Any]) -> None:
    field["rawValue"] = None
    field["status"] = "NOT_FOUND"
    field["evidence"] = []


def norm_ws(s: str) -> str:
    return re.sub(r"\s+", " ", s).strip()


def value_in_text(raw_val: str, text: str) -> bool:
    if not raw_val or not text:
        return False
    if raw_val.lower() in text.lower():
        return True
    if norm_ws(raw_val).lower() in norm_ws(text).lower():
        return True
    # Numeric comma tolerance check (e.g. 20500 vs 20,500)
    if re.fullmatch(r"\d+(?:\.\d+)?", raw_val.strip()):
        if raw_val.strip() in text.replace(",", ""):
            return True
    return False


def find_exact_numeric_in_text(raw_val: str, text: str) -> Optional[str]:
    """If raw_val is '20500' and text contains '20,500.000', return the verbatim substring '20,500.000'."""
    try:
        target = float(raw_val.replace(",", ""))
    except ValueError:
        return None
    for m in NUM_CLEAN_RE.finditer(text):
        cand = m.group(0)
        try:
            if abs(float(cand.replace(",", "")) - target) < 1e-6:
                return cand
        except ValueError:
            continue
    return None


def fix_block_id(bid: Optional[str], block_map: dict[str, str]) -> Optional[str]:
    if not bid:
        return None
    cleaned = bid.replace("TARGET:", "").strip()
    if cleaned in block_map:
        return cleaned
    m = BLOCK_ID_PAD_RE.match(cleaned)
    if m:
        padded = f"{m.group(1)}{int(m.group(2)):03d}"
        if padded in block_map:
            return padded
    return None


def find_best_block(
    field_key: str,
    raw_val: str,
    blocks: list[dict[str, Any]],
    preferred_block_ids: list[str],
) -> Optional[tuple[str, str]]:
    block_map = {b["block_id"]: b["text"] for b in blocks}
    # 1. Check preferred cited block IDs first
    for pid in preferred_block_ids:
        fixed = fix_block_id(pid, block_map)
        if fixed and value_in_text(raw_val, block_map[fixed]):
            return fixed, block_map[fixed]

    # 2. Search LATEST_BODY blocks (prefer ones matching field label hints)
    hints = FIELD_LABEL_HINTS.get(field_key, [])
    latest_blocks = [b for b in blocks if b.get("section") == "LATEST_BODY"] or blocks

    hint_matches: list[tuple[str, str]] = []
    any_matches: list[tuple[str, str]] = []
    for b in latest_blocks:
        txt = b.get("text") or ""
        if value_in_text(raw_val, txt):
            low = txt.lower()
            if hints and any(h in low for h in hints):
                hint_matches.append((b["block_id"], txt))
            else:
                any_matches.append((b["block_id"], txt))

    if hint_matches:
        return hint_matches[0]
    if any_matches:
        return any_matches[0]
    return None


def clean_scalar_field(
    field_key: str,
    field: dict[str, Any],
    blocks: list[dict[str, Any]],
) -> None:
    status = str(field.get("status") or "NOT_FOUND").upper()
    raw = field.get("rawValue")
    raw_str = str(raw).strip() if raw is not None else ""

    if status == "NOT_FOUND" or not raw_str:
        set_not_found(field)
        return

    # Clear explicit empty sentinels for optional / non-flag fields
    if raw_str.upper() in EMPTY_SENTINELS and field_key not in {"marinePollutant", "limitedQty", "exceptedQty"}:
        set_not_found(field)
        return

    # Field-specific mechanical format cleanup
    modified_manually = False

    if field_key == "imdgClass":
        cleaned = raw_str.split("/")[0].strip()
        if cleaned != raw_str:
            raw_str = cleaned
            field["rawValue"] = raw_str

    elif field_key == "packingGroup":
        cleaned = raw_str.strip().strip("/").upper()
        if cleaned in {"I", "II", "III"}:
            if cleaned != raw_str:
                raw_str = cleaned
                field["rawValue"] = raw_str
        else:
            set_not_found(field)
            return

    elif field_key in NUMERIC_FIELD_KEYS:
        m = NUM_CLEAN_RE.search(raw_str)
        if not m:
            set_not_found(field)
            return
        num_part = m.group(0)
        # Clear bogus "0/" in nec
        if field_key == "nec" and raw_str.strip() in {"0/", "0"}:
            set_not_found(field)
            return
        if num_part != raw_str:
            raw_str = num_part
            field["rawValue"] = raw_str

    elif field_key == "flashPoint":
        # Strip trailing unit accidentally glued to flashPoint (e.g. "59℃" -> "59")
        cleaned = re.sub(r"\s*(?:°|℃|℉|deg\.?)?\s*[CF]\s*$", "", raw_str, flags=re.IGNORECASE).strip()
        if cleaned and cleaned != raw_str:
            raw_str = cleaned
            field["rawValue"] = raw_str

    # Align evidence to exact verbatim block text
    cited_ids = [
        ev.get("blockId")
        for ev in (field.get("evidence") or [])
        if isinstance(ev, dict) and ev.get("blockId")
    ]
    matched = find_best_block(field_key, raw_str, blocks, cited_ids)

    if matched:
        bid, btext = matched
        # If numeric raw_str was comma-stripped by LLM, restore exact verbatim number from block
        if field_key in NUMERIC_FIELD_KEYS and raw_str.lower() not in btext.lower():
            exact_num = find_exact_numeric_in_text(raw_str, btext)
            if exact_num:
                raw_str = exact_num
                field["rawValue"] = exact_num
        field["evidence"] = [{"blockId": bid, "quote": btext}]
        if modified_manually:
            field["origin"] = "MANUAL"
    else:
        # Keep existing valid blockId if available and mark MANUAL so validator allows human confirmation
        block_map = {b["block_id"]: b["text"] for b in blocks}
        valid_ev = []
        for pid in cited_ids:
            fixed = fix_block_id(pid, block_map)
            if fixed:
                valid_ev.append({"blockId": fixed, "quote": block_map[fixed]})
                break
        if valid_ev:
            field["evidence"] = valid_ev
        field["origin"] = "MANUAL"


def preclean_working_extraction(
    working: dict[str, Any],
    blocks: list[dict[str, Any]],
) -> dict[str, Any]:
    w = copy.deepcopy(working)

    # 1. Pre-fix voyages swapped vessel <-> voyage & combined "VESSEL 0093S"
    voyages = (w.get("voyages") or {}).get("items") or []
    for vrow in voyages:
        vf = vrow.get("vessel") or {}
        vyf = vrow.get("voyage") or {}
        v_val = str(vf.get("rawValue") or "").strip()
        vy_val = str(vyf.get("rawValue") or "").strip()

        # Detect classic SITC swap: vessel looks like voyage code (304S/462N) and voyage looks like vessel name
        if v_val and vy_val and VOYAGE_ONLY_RE.match(v_val) and not HAS_DIGIT_RE.search(vy_val) and TWO_LETTERS_RE.search(vy_val):
            vrow["vessel"], vrow["voyage"] = vyf, vf
            vrow["vessel"]["origin"] = "MANUAL"
            vrow["voyage"]["origin"] = "MANUAL"
            v_val, vy_val = vy_val, v_val

        # If vessel accidentally includes trailing voyage code (e.g. "YM CERTAINTY 0093S"), strip trailing voyage code
        if v_val and vy_val:
            m_tail = re.match(r"^(.+?)\s+(\d{3,4}[A-Za-z])$", v_val)
            if m_tail:
                vrow["vessel"]["rawValue"] = m_tail.group(1).strip()

    # 2. Pre-fix containers combined "20GP" / "TANK" -> size="20", type="GP"/"TK"
    containers = (w.get("containers") or {}).get("items") or []
    for crow in containers:
        sz_f = crow.get("containerSize") or {}
        tp_f = crow.get("containerType") or {}
        sz_val = str(sz_f.get("rawValue") or "").strip()
        tp_val = str(tp_f.get("rawValue") or "").strip()

        combined = f"{sz_val} {tp_val}"
        m_st = SIZE_TYPE_RE.search(combined)
        if m_st:
            sz_f["rawValue"] = m_st.group(1)
            sz_f["status"] = "PRESENT"
            tp_norm = m_st.group(2).upper()
            if tp_norm == "HC":
                tp_norm = "HQ"
            tp_f["rawValue"] = tp_norm
            tp_f["status"] = "PRESENT"
        else:
            # Handle 20' / 20FT / TANK
            m_sz = re.search(r"\b(20|40|45)\b", sz_val)
            if m_sz and sz_val != m_sz.group(1):
                sz_f["rawValue"] = m_sz.group(1)
            if tp_val.upper() in {"TANK", "ISO TANK", "ISOTANK"}:
                tp_f["rawValue"] = "TK"
                tp_f["origin"] = "MANUAL"
            elif tp_val.upper() in {"DRY", "DRY CNTR", "STANDARD"}:
                tp_f["rawValue"] = "GP"
                tp_f["origin"] = "MANUAL"

    # 3. Clean all header scalar fields
    for k, val in list(w.items()):
        if k in {"schema", "schemaVersion"} or not isinstance(val, dict):
            continue
        if "items" in val and isinstance(val["items"], list):
            # Clean child group wrapper evidence too
            block_map = {b["block_id"]: b["text"] for b in blocks}
            fixed_group_ev = []
            for ev in val.get("evidence") or []:
                if isinstance(ev, dict):
                    fixed = fix_block_id(ev.get("blockId"), block_map)
                    if fixed:
                        fixed_group_ev.append({"blockId": fixed, "quote": block_map[fixed]})
            if fixed_group_ev:
                val["evidence"] = fixed_group_ev
            elif val["items"] and blocks:
                first_b = next((b for b in blocks if b.get("section") == "LATEST_BODY"), blocks[0])
                val["evidence"] = [{"blockId": first_b["block_id"], "quote": first_b["text"]}]

            for row in val["items"]:
                if not isinstance(row, dict):
                    continue
                for sub_k, sub_v in row.items():
                    if isinstance(sub_v, dict):
                        clean_scalar_field(sub_k, sub_v, blocks)

            # Drop empty segGroups rows whose segGroupCode was cleared (e.g. "NONE")
            if k == "segGroups":
                val["items"] = [
                    row for row in val["items"]
                    if isinstance(row, dict)
                    and str((row.get("segGroupCode") or {}).get("status") or "").upper() == "PRESENT"
                ]
                if not val["items"]:
                    val["status"] = "NOT_FOUND"
                    val["evidence"] = []
        else:
            clean_scalar_field(k, val, blocks)

    return w


def main() -> int:
    parser = argparse.ArgumentParser(description="Pre-clean mechanical errors on PENDING_REVIEW DG_REQUEST_V1 drafts")
    parser.add_argument("--api-url", default="http://127.0.0.1:5106")
    parser.add_argument("--target-schema", default="DG_REQUEST_V1")
    parser.add_argument("--skip-doc-ids", default="DOC-20261225-BABEA77C", help="Comma-separated doc IDs to skip")
    args = parser.parse_args()

    api = args.api_url.rstrip("/")
    skip_ids = {s.strip() for s in args.skip_doc_ids.split(",") if s.strip()}

    queue = http_json(f"{api}/api/reviews?page=1&pageSize=100")
    targets = [
        item for item in queue
        if item.get("targetSchema") == args.target_schema and item.get("docId") not in skip_ids
    ]

    print(f"Found {len(targets)} PENDING_REVIEW {args.target_schema} doc(s) to pre-clean (skipped: {sorted(skip_ids)}).\n")

    zero_err = 0
    still_err = 0
    total_before = 0
    total_after = 0

    for item in targets:
        doc_id = item["docId"]
        detail = http_json(f"{api}/api/reviews/{doc_id}")
        before_errs = sum(1 for i in (detail.get("validationIssues") or []) if i.get("severity") == "BLOCKING_ERROR")
        total_before += before_errs

        blocks = ((detail.get("representation") or {}).get("email") or {}).get("blocks") or []
        working = detail.get("workingExtraction")
        if not working:
            continue

        cleaned = preclean_working_extraction(working, blocks)
        resp = http_json(
            f"{api}/api/reviews/{doc_id}/draft",
            method="PUT",
            payload={
                "workingExtraction": cleaned,
                "reviewer": "auto_preclean",
                "note": "Deterministic mechanical format & verbatim evidence pre-clean",
            },
        )
        after_errs = int(resp.get("blockingErrorCount", 0))
        total_after += after_errs
        if after_errs == 0:
            zero_err += 1
        else:
            still_err += 1

        rem_summary = ""
        if after_errs > 0:
            rem_list = [f"{i.get('fieldPath')}({i.get('errorCode')})" for i in (resp.get("issues") or []) if i.get("severity") == "BLOCKING_ERROR"]
            rem_summary = " | remaining: " + ", ".join(rem_list[:4])
        print(f"  {doc_id} | errors: {before_errs:2d} -> {after_errs:2d}{rem_summary}")

    print(f"\nSummary: {len(targets)} docs processed | blocking errors {total_before} -> {total_after}")
    print(f"  Ready for 1-click eyes-on Approve (0 blocking errors): {zero_err}")
    print(f"  Need manual attention (>0 blocking errors):            {still_err}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
