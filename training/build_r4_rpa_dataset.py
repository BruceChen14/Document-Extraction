"""
Round 4 Clean Dataset Builder for DG_REQUEST_V1 (Sparse Evidence JSON).

Principles:
1. Parses raw .msg files with the fixed msg_parser (gb2312 safe + Outlook HTML quote stripping).
2. Aligns ALL non-mapped (source-direct) fields with Oracle RPA_table (REQUEST_FLAG='A') conventions:
   - outerPkgType = UN Packaging Code (3H1, 5M2, 1A1, 31HA1, 4G, 13H3, TK, PALLETS, ...)
   - flashPoint = strictly from Flashpoint line only (omitted when blank / NIL / NA)
   - packingGroup = I / II / III extracted reliably even from 'II/5H4' or 'III/31HA1'
   - addInfo, otherDetails, goodsAddInfo, flashPointUnit, capacityUnit, outerPkgDesc omitted (matching RPA blank cols)
   - Multi-item emails (1..11 goods) extracted in full for both TSL_TEMPLATE_A and SITC_TEMPLATE_A
3. Keeps internal-mapping fields (vessel, voyage, pol, dport, pod, containerType, marinePollutant,
   limitedQty, weight units, total weight on multi-container shipments) as verbatim email text with
   exact blockId+quote evidence so the LLM never hallucinates internal company lookup codes.
4. Enforces strict goods-count & UN-number verification against RPA_FLAG_A: any sample that does not
   cleanly match RPA truth is flagged & excluded from training (zero silent label poisoning).
"""
from __future__ import annotations

import csv
import json
import os
import re
import sqlite3
import sys
from collections import Counter, defaultdict
from pathlib import Path
from typing import Any, Optional

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT / "parser"))
from document_parser.msg_parser import parse_msg_document

SYS_PROMPT = "TASK=EXTRACT SCHEMA=DG_REQUEST_V1 VERSION=1.0 MODE=EVIDENCE_STRICT_SPARSE"
MAIL_DIR = REPO_ROOT / "DG testing" / "mail"
EXPORT_DIR = REPO_ROOT / "DG testing" / "RPA table" / "exports"
MANIFEST_CSV = EXPORT_DIR / "r4_train_val_ref_manifest.csv"
RPA_JSON = EXPORT_DIR / "rpa_flagA_answer_key.json"
BAK_DB = EXPORT_DIR / "doc_engine.db.bak_20261231_before_rpa_gt"
OUT_DIR = REPO_ROOT / "training" / "reports" / "splits_dg_request_v1_r4_sparse"

CANCEL_RE = re.compile(
    r"(?:please\s+(?:disregard|ignore|cancel)|kindly\s+(?:disregard|ignore|cancel)|cancel\s+(?:this|below)\s+(?:application|request|booking))",
    re.IGNORECASE,
)
UN_CODE_RE = re.compile(r"\b(\d{1,2}[A-Z]{1,2}\d?)\b")


def norm_num_str(s: Optional[str]) -> str:
    if not s:
        return ""
    s2 = re.sub(r"[,\s]+", "", str(s))
    m = re.match(r"^([+-]?\d+(?:\.\d+)?)", s2)
    if not m:
        return s2.upper()
    f = float(m.group(1))
    return str(int(f)) if f.is_integer() else f"{f:.4f}".rstrip("0").rstrip(".")


def norm_unno(s: Optional[str]) -> str:
    m = re.search(r"(\d{4})", str(s or ""))
    return m.group(1) if m else ""


def clean_val(v: Optional[str]) -> Optional[str]:
    if v is None:
        return None
    s = re.sub(r"\s+", " ", str(v)).strip()
    if not s or s.upper() in {"N/A", "NA", "NIL", "NONE", "-", "/", "--", "NO."}:
        return None
    return s


def field_obj(val: Optional[str], block_id: str, quote: str) -> Optional[dict[str, Any]]:
    v = clean_val(val)
    if not v or not block_id:
        return None
    return {
        "rawValue": v,
        "evidence": [{"blockId": block_id, "quote": quote}],
    }


def build_user_prompt(rep) -> str:
    hdr = rep.email.headers
    lines = ["=== EMAIL HEADERS ==="]
    if hdr.subject:
        lines.append(f"Subject: {hdr.subject}")
    if hdr.from_address:
        lines.append(f"From: {hdr.from_address}")
    if hdr.to_addresses:
        lines.append(f"To: {'; '.join(hdr.to_addresses)}")
    if hdr.sent_date:
        lines.append(f"Date: {hdr.sent_date}")
    lines.append("")
    for blk in rep.email.blocks:
        if blk.section == "LATEST_BODY":
            lines.append(f"[TARGET:{blk.block_id}] {blk.text}")
    return "<TARGET_DOCUMENT>\n" + "\n\n".join(lines) + "\n</TARGET_DOCUMENT>"


def parse_tsl_template_a(rep) -> dict[str, Any]:
    """Deterministic parser for TSL_TEMPLATE_A (01: .. 25: numbered format) supporting 1..N goods & multi containers."""
    blks = [b for b in rep.email.blocks if b.section == "LATEST_BODY"]
    subject = rep.email.headers.subject or ""

    out: dict[str, Any] = {
        "schema": "DG_REQUEST_V1",
        "schemaVersion": "1.0",
    }

    # Regexes for numbered TSL_A lines
    def kv_after_colon(text: str) -> str:
        # e.g. "01: Booking No : 750BK6029317" -> after last/second colon
        m = re.match(r"^\s*\d{1,2}\s*:\s*[^:]+:\s*(.*)$", text)
        return m.group(1).strip() if m else ""

    v1_vessel = v1_voy = v1_pol = v1_pod = v1_final = None
    v2_vessel = v2_voy = v2_pot = None
    containers: list[dict[str, Any]] = []
    goods: list[dict[str, Any]] = []
    cur_g: Optional[dict[str, Any]] = None
    cur_wgt_unit: tuple[Optional[str], str, str] = (None, "", "")

    def flush_g():
        nonlocal cur_g
        if cur_g and any(k in cur_g for k in ("unNo", "psn", "imdgClass")):
            goods.append(cur_g)
        cur_g = None

    for b in blks:
        t = b.text.strip()
        bid = b.block_id

        # 01: Booking No
        if re.match(r"^0?1\s*:\s*Booking", t, re.I):
            val = kv_after_colon(t)
            if val and "bookingRef" not in out:
                f = field_obj(val, bid, t)
                if f:
                    out["bookingRef"] = f
        elif re.match(r"^0?2\s*:\s*1st\s*Vessel", t, re.I):
            val = kv_after_colon(t)
            if val and not v1_vessel:
                v1_vessel = (val, bid, t)
        elif re.match(r"^0?3\s*:\s*1st\s*Voyage", t, re.I):
            val = kv_after_colon(t)
            if val and not v1_voy:
                v1_voy = (val, bid, t)
        elif re.match(r"^0?4\s*:\s*POL", t, re.I):
            val = kv_after_colon(t)
            if val and not v1_pol:
                v1_pol = (val, bid, t)
        elif re.match(r"^0?6\s*:\s*2nd\s*Vessel", t, re.I):
            val = kv_after_colon(t)
            if val and not v2_vessel:
                v2_vessel = (val, bid, t)
        elif re.match(r"^0?7\s*:\s*2nd\s*Voyage", t, re.I):
            val = kv_after_colon(t)
            if val and not v2_voy:
                v2_voy = (val, bid, t)
        elif re.match(r"^0?8\s*:\s*Port\s*of\s*Transfer", t, re.I):
            val = kv_after_colon(t)
            if val and not v2_pot:
                v2_pot = (val, bid, t)
        elif re.match(r"^0?9\s*:\s*POD", t, re.I):
            val = kv_after_colon(t)
            if val and not v1_pod:
                v1_pod = (val, bid, t)
        elif re.match(r"^11\s*:\s*Final\s*Destination", t, re.I):
            val = kv_after_colon(t)
            if val and not v1_final:
                v1_final = (val, bid, t)
        elif re.match(r"^14\s*:\s*Container", t, re.I):
            # e.g. "14: Container_Type: 20GP Ctnr Num: 1" or multiple pairs on same/multiple lines
            pairs = re.findall(r"(20|40)\s*([A-Za-z]{2})\s*(?:Ctnr\s*Num\s*:\s*|\*|x)(\d+)", t, re.I)
            if not pairs:
                m_ct = re.search(r"Container_Type\s*:\s*(20|40)\s*([A-Za-z]{2})", t, re.I)
                m_num = re.search(r"Ctnr\s*Num\s*:\s*(\d+)", t, re.I)
                if m_ct:
                    pairs = [(m_ct.group(1), m_ct.group(2), m_num.group(1) if m_num else "1")]
            for sz, tp, cnt in pairs:
                c_item = {}
                c_item["containerCount"] = field_obj(cnt, bid, t)
                c_item["containerSize"] = field_obj(sz, bid, t)
                c_item["containerType"] = field_obj(tp.upper(), bid, t)
                c_item = {k: v for k, v in c_item.items() if v}
                if c_item:
                    containers.append(c_item)
        elif re.match(r"^15\s*:\s*UN\s*(?:No\.?|Number)", t, re.I):
            flush_g()
            cur_g = {}
            val = norm_unno(kv_after_colon(t))
            if val:
                cur_g["unNo"] = field_obj(val, bid, t)
        elif re.match(r"^16\s*:\s*IMCO\s*Class", t, re.I):
            if cur_g is None:
                cur_g = {}
            val = kv_after_colon(t)
            # e.g. "8/" or "3/6.1" -> primary class before "/"
            primary = val.split("/")[0].strip() if val else ""
            m_cl = re.match(r"^(\d(?:\.\d)?)", primary)
            if m_cl:
                cur_g["imdgClass"] = field_obj(m_cl.group(1), bid, t)
        elif re.match(r"^17\s*:\s*Proper\s*Shipping\s*Name", t, re.I):
            if cur_g is None:
                cur_g = {}
            val = kv_after_colon(t)
            f = field_obj(val, bid, t)
            if f:
                cur_g["psn"] = f
        elif re.match(r"^18\s*:\s*Technical\s*Name", t, re.I):
            if cur_g is None:
                cur_g = {}
            val = kv_after_colon(t)
            f = field_obj(val, bid, t)
            if f:
                cur_g["techName"] = f
        elif re.match(r"^19\s*:\s*Limited\s*Quantity", t, re.I):
            if cur_g is None:
                cur_g = {}
            val = kv_after_colon(t)
            parts = [p.strip() for p in val.split("/")]
            lq = parts[0] if len(parts) > 0 else ""
            eq = parts[1] if len(parts) > 1 else ""
            if lq.upper() in {"Y", "YES", "LQ", "TLQ", "1"}:
                cur_g["limitedQty"] = field_obj(lq.upper() if lq != "1" else "YES", bid, t)
            if eq.upper() in {"Y", "YES", "E1", "E2", "E3", "E4", "E5"}:
                cur_g["exceptedQty"] = field_obj(eq.upper(), bid, t)
        elif re.match(r"^20\s*:\s*Gross\s*/\s*Net\s*Weight", t, re.I):
            if cur_g is None:
                cur_g = {}
            val = kv_after_colon(t)
            m_u = re.search(r"in\s*Unit\s*([A-Za-z]+)", t, re.I)
            unit = m_u.group(1).upper() if m_u else "KGS"
            parts = [p.strip() for p in val.split("/")]
            gw = norm_num_str(parts[0]) if len(parts) > 0 else ""
            nw = norm_num_str(parts[1]) if len(parts) > 1 else ""
            if gw:
                cur_g["grossWeight"] = field_obj(gw, bid, t)
                cur_g["grossWeightUnit"] = field_obj(unit, bid, t)
            if nw:
                cur_g["netWeight"] = field_obj(nw, bid, t)
                cur_g["netWeightUnit"] = field_obj(unit, bid, t)
        elif re.match(r"^21\s*:\s*Number\s*and\s*Type\s*of\s*Outer", t, re.I):
            if cur_g is None:
                cur_g = {}
            val = kv_after_colon(t)
            if val:
                m_q = re.match(r"^(\d+(?:\.\d+)?)\s*(.*)$", val)
                if m_q:
                    cur_g["outerPkgQty"] = field_obj(norm_num_str(m_q.group(1)), bid, t)
                    rem = m_q.group(2).strip()
                    # Save fallback outerPkgType only if line 24 doesn't provide UN code
                    if rem:
                        cur_g["_fallback_outer_type"] = (rem, bid, t)
        elif re.match(r"^22\s*:\s*Number\s*and\s*Type\s*of\s*Inner", t, re.I):
            if cur_g is None:
                cur_g = {}
            val = kv_after_colon(t)
            if val and val.upper() not in {"NO", "NIL", "N/A", "NONE", "0"}:
                m_q = re.match(r"^(\d+(?:\.\d+)?)\s*(.*)$", val)
                if m_q and norm_num_str(m_q.group(1)) != "0":
                    cur_g["innerPkgQty"] = field_obj(norm_num_str(m_q.group(1)), bid, t)
                    rem = clean_val(m_q.group(2))
                    if rem:
                        cur_g["innerPkgType"] = field_obj(rem, bid, t)
        elif re.match(r"^23\s*:\s*Flash\s*point", t, re.I):
            if cur_g is None:
                cur_g = {}
            val = kv_after_colon(t)
            # Strictly extract temperature number only from line 23!
            if val and val.upper() not in {"NO", "NIL", "N/A", "NA", "NONE", "-", "NOT APPLICABLE"}:
                m_fp = re.search(r"([+-]?\d+(?:\.\d+)?)", val)
                if m_fp:
                    cur_g["flashPoint"] = field_obj(norm_num_str(m_fp.group(1)), bid, t)
        elif re.match(r"^24\s*:\s*Packing\s*Group", t, re.I):
            if cur_g is None:
                cur_g = {}
            val = kv_after_colon(t)
            if val:
                parts = [p.strip() for p in val.split("/")]
                pg_raw = parts[0] if len(parts) > 0 else ""
                code_raw = "/".join(parts[1:]).strip() if len(parts) > 1 else ""
                m_pg = re.search(r"\b(III|II|I)\b", pg_raw.upper())
                if m_pg:
                    cur_g["packingGroup"] = field_obj(m_pg.group(1), bid, t)
                # Extract UN packaging code (e.g. 3H1, 5H4, 31HA1, 1A1, 4G, 13H3, TK, T/C -> TK)
                code_clean = clean_val(code_raw)
                if code_clean:
                    cu = code_clean.upper()
                    if cu in {"T/C", "TC", "TANK", "ISO TANK", "ISOTANK"}:
                        cu = "TK"
                    cur_g["outerPkgType"] = field_obj(cu, bid, t)
        elif re.match(r"^25\s*:\s*Marine\s*Pollutant", t, re.I):
            if cur_g is None:
                cur_g = {}
            val = kv_after_colon(t)
            if val:
                f = field_obj(val.upper(), bid, t)
                if f:
                    cur_g["marinePollutant"] = f

    flush_g()

    # Finalize outerPkgType fallback (if line 24 didn't have code, e.g. ISO TANK / UNIT)
    for g in goods:
        fb = g.pop("_fallback_outer_type", None)
        if "outerPkgType" not in g and fb:
            rem, bid, q = fb
            u = rem.upper()
            if "TANK" in u or u == "TK":
                g["outerPkgType"] = field_obj("TK", bid, q)
            elif "PALLET" in u or u in {"PLT", "PLTS"}:
                g["outerPkgType"] = field_obj("PALLETS", bid, q)
            else:
                g["outerPkgType"] = field_obj(rem, bid, q)

    # Build voyages (1st leg + optional 2nd leg if present)
    voyages: list[dict[str, Any]] = []
    if v1_vessel or v1_voy:
        v = {}
        if v1_vessel: v["vessel"] = field_obj(*v1_vessel)
        if v1_voy: v["voyage"] = field_obj(*v1_voy)
        if v1_pol: v["pol"] = field_obj(*v1_pol)
        if v2_vessel and v2_pot:
            v["dport"] = field_obj(*v2_pot)
        elif v1_pod:
            v["dport"] = field_obj(*v1_pod)
        if v1_final and not v2_vessel:
            v["pod"] = field_obj(*v1_final)
        elif v1_pod and not v2_vessel:
            v["pod"] = field_obj(*v1_pod)
        v = {k: val for k, val in v.items() if val}
        if v:
            voyages.append(v)
    if v2_vessel or v2_voy:
        v = {}
        if v2_vessel: v["vessel"] = field_obj(*v2_vessel)
        if v2_voy: v["voyage"] = field_obj(*v2_voy)
        if v2_pot: v["pol"] = field_obj(*v2_pot)
        if v1_pod: v["dport"] = field_obj(*v1_pod)
        if v1_final: v["pod"] = field_obj(*v1_final)
        elif v1_pod: v["pod"] = field_obj(*v1_pod)
        v = {k: val for k, val in v.items() if val}
        if v:
            voyages.append(v)

    if voyages:
        out["voyages"] = {"items": voyages}
    if containers:
        out["containers"] = {"items": containers}
    if goods:
        out["goods"] = {"items": goods}
    return out


def parse_sitc_template_a(rep) -> dict[str, Any]:
    """Deterministic parser for SITC_TEMPLATE_A supporting single & multi-cargo (Cargo1..Cargo10) emails."""
    blks = [b for b in rep.email.blocks if b.section == "LATEST_BODY"]
    out: dict[str, Any] = {
        "schema": "DG_REQUEST_V1",
        "schemaVersion": "1.0",
    }

    # Pre-merge split number/label blocks like "[B005] 1." + "[B006] Booking ref no. : X"
    # We keep original block_id of the value-bearing block!
    voy: dict[str, Any] = {}
    containers: list[dict[str, Any]] = []
    goods: list[dict[str, Any]] = []
    cur_g: Optional[dict[str, Any]] = None

    def flush_g():
        nonlocal cur_g
        if cur_g and any(k in cur_g for k in ("unNo", "psn", "imdgClass")):
            goods.append(cur_g)
        cur_g = None

    def after_colon_or_next(idx_i: int, text: str) -> tuple[str, str, str]:
        m = re.search(r"[:：]\s*(.*)$", text)
        val = m.group(1).strip() if m else ""
        if val:
            return val, blks[idx_i].block_id, blks[idx_i].text.strip()
        if idx_i + 1 < len(blks):
            nxt = blks[idx_i + 1].text.strip()
            # Only consume next block if it's a value line (not another numbered/colon label or Cargo marker)
            if nxt and not re.match(r"^(?:Cargo\s*\d+|\d{1,2}\s*[.)]\s*$|[^:：]{2,35}[:：])", nxt, re.I):
                return nxt, blks[idx_i + 1].block_id, nxt
        return "", blks[idx_i].block_id, blks[idx_i].text.strip()

    # Track whether we have seen container summary line ("Below cargo totally 1*20GP")
    for idx, b in enumerate(blks):
        t = b.text.strip()
        bid = b.block_id
        tl = t.lower()

        # Check standalone "Below cargo totally 2*40HC" or "1*20’GP"
        if not containers and re.search(r"\b(\d+)\s*[*xX×]\s*(20|40)\s*['’]?\s*([A-Za-z]{2})\b", t) and ("totally" in tl or "cargo" in tl or "container" in tl or "cntr" in tl or "ctnr" in tl or "quantity" in tl):
            for cnt, sz, tp in re.findall(r"\b(\d+)\s*[*xX×]\s*(20|40)\s*['’]?\s*([A-Za-z]{2})\b", t):
                c_item = {
                    "containerCount": field_obj(cnt, bid, t),
                    "containerSize": field_obj(sz, bid, t),
                    "containerType": field_obj(tp.upper(), bid, t),
                }
                c_item = {k: v for k, v in c_item.items() if v}
                if c_item:
                    containers.append(c_item)

        # Cargo section boundary: "Cargo1", "Cargo 2"
        if re.match(r"^Cargo\s*\d+\b", t, re.I):
            flush_g()
            cur_g = {}
            continue

        # Key-value line detection (strip optional leading "1." / "10.")
        t_no_num = re.sub(r"^\d{1,2}\s*[.)]\s*", "", t).strip()
        t_no_num_l = t_no_num.lower()

        if "booking ref" in t_no_num_l and (":" in t_no_num or "：" in t_no_num):
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            if val and "bookingRef" not in out:
                f = field_obj(val, v_bid, v_q)
                if f:
                    out["bookingRef"] = f
            elif cur_g and any(k in cur_g for k in ("unNo", "psn")):
                flush_g()
                cur_g = {}
        elif re.match(r"^shipper\s*ref", t_no_num_l):
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            if val and "reqNo" not in out:
                f = field_obj(val, v_bid, v_q)
                if f:
                    out["reqNo"] = f
        elif re.match(r"^voyage\b", t_no_num_l) and ("vessel" not in t_no_num_l):
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            if val and "voyage" not in voy:
                f = field_obj(val, v_bid, v_q)
                if f:
                    voy["voyage"] = f
        elif re.match(r"^vessel\b", t_no_num_l):
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            if val and "vessel" not in voy:
                f = field_obj(val, v_bid, v_q)
                if f:
                    voy["vessel"] = f
        elif re.match(r"^(?:pol|port\s*of\s*loading)\b", t_no_num_l):
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            if val and "pol" not in voy:
                f = field_obj(val, v_bid, v_q)
                if f:
                    voy["pol"] = f
        elif re.match(r"^(?:pod|port\s*of\s*discharge)\b", t_no_num_l):
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            if val and "dport" not in voy:
                f = field_obj(val, v_bid, v_q)
                if f:
                    voy["dport"] = f
                    voy["pod"] = f
        elif re.match(r"^(?:container|cntr|ctnr)\b", t_no_num_l) and not containers:
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            for cnt, sz, tp in re.findall(r"\b(\d+)\s*[*xX×]\s*(20|40)\s*['’]?\s*([A-Za-z]{2})\b", val):
                c_item = {
                    "containerCount": field_obj(cnt, v_bid, v_q),
                    "containerSize": field_obj(sz, v_bid, v_q),
                    "containerType": field_obj(tp.upper(), v_bid, v_q),
                }
                c_item = {k: v for k, v in c_item.items() if v}
                if c_item:
                    containers.append(c_item)
        elif re.match(r"^un\s*(?:no\.?|number|#)?\s*[:：]", t_no_num_l):
            if cur_g and "unNo" in cur_g:
                flush_g()
            if cur_g is None:
                cur_g = {}
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            val_un = norm_unno(val)
            if val_un:
                cur_g["unNo"] = field_obj(val_un, v_bid, v_q)
        elif re.match(r"^(?:imdg|imo|imco)?\s*class\b", t_no_num_l):
            if cur_g is None:
                cur_g = {}
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            m_cl = re.match(r"^(\d(?:\.\d)?)", val)
            if m_cl:
                cur_g["imdgClass"] = field_obj(m_cl.group(1), v_bid, v_q)
        elif re.match(r"^proper\s*shipping\s*name", t_no_num_l) or re.match(r"^psn\b", t_no_num_l):
            if cur_g is None:
                cur_g = {}
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            f = field_obj(val, v_bid, v_q)
            if f:
                cur_g["psn"] = f
        elif re.match(r"^technical\s*name", t_no_num_l):
            if cur_g is None:
                cur_g = {}
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            f = field_obj(val, v_bid, v_q)
            if f:
                cur_g["techName"] = f
        elif re.match(r"^packing\s*group\b", t_no_num_l):
            if cur_g is None:
                cur_g = {}
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            m_pg = re.search(r"\b(III|II|I)\b", val.upper())
            if m_pg:
                cur_g["packingGroup"] = field_obj(m_pg.group(1), v_bid, v_q)
        elif re.match(r"^flash\s*point", t_no_num_l):
            if cur_g is None:
                cur_g = {}
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            if val and val.upper() not in {"NO", "NIL", "N/A", "NA", "NONE", "-"}:
                m_fp = re.search(r"([+-]?\d+(?:\.\d+)?)", val)
                if m_fp:
                    cur_g["flashPoint"] = field_obj(norm_num_str(m_fp.group(1)), v_bid, v_q)
        elif re.match(r"^(?:total\s*)?gross\s*weight", t_no_num_l):
            if cur_g is None:
                cur_g = {}
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            m_w = re.search(r"(\d[\d,]*(?:\.\d+)?)\s*(KGS?|MT)?", val, re.I)
            if m_w:
                cur_g["grossWeight"] = field_obj(norm_num_str(m_w.group(1)), v_bid, v_q)
                if m_w.group(2):
                    cur_g["grossWeightUnit"] = field_obj(m_w.group(2).upper(), v_bid, v_q)
        elif re.match(r"^(?:total\s*)?net\s*weight", t_no_num_l):
            if cur_g is None:
                cur_g = {}
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            m_w = re.search(r"(\d[\d,]*(?:\.\d+)?)\s*(KGS?|MT)?", val, re.I)
            if m_w:
                cur_g["netWeight"] = field_obj(norm_num_str(m_w.group(1)), v_bid, v_q)
                if m_w.group(2):
                    cur_g["netWeightUnit"] = field_obj(m_w.group(2).upper(), v_bid, v_q)
        elif re.match(r"^number.*outer\s*pkg", t_no_num_l) or re.match(r"^outer\s*pack", t_no_num_l):
            if cur_g is None:
                cur_g = {}
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            if val:
                m_q = re.match(r"^(\d+(?:\.\d+)?)\s*(.*)$", val)
                if m_q:
                    cur_g["outerPkgQty"] = field_obj(norm_num_str(m_q.group(1)), v_bid, v_q)
                    rem = m_q.group(2).strip()
                    if rem:
                        cur_g["_fallback_outer_type"] = (rem, v_bid, v_q)
        elif re.match(r"^number.*inner\s*pkg", t_no_num_l) or re.match(r"^inner\s*pack", t_no_num_l):
            if cur_g is None:
                cur_g = {}
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            if val and val.upper() not in {"NO", "NIL", "N/A", "NONE", "0"}:
                m_q = re.match(r"^(\d+(?:\.\d+)?)\s*(.*)$", val)
                if m_q and norm_num_str(m_q.group(1)) != "0":
                    cur_g["innerPkgQty"] = field_obj(norm_num_str(m_q.group(1)), v_bid, v_q)
                    rem = clean_val(m_q.group(2))
                    if rem:
                        cur_g["innerPkgType"] = field_obj(rem, v_bid, v_q)
        elif re.match(r"^packing\s*code", t_no_num_l) or re.match(r"^pkg\s*code", t_no_num_l):
            if cur_g is None:
                cur_g = {}
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            val_c = clean_val(val)
            if val_c:
                m_uc = UN_CODE_RE.search(val_c.upper())
                code = m_uc.group(1) if m_uc else val_c.upper()
                cur_g["outerPkgType"] = field_obj(code, v_bid, v_q)
        elif re.match(r"^marine\s*pollutant", t_no_num_l):
            if cur_g is None:
                cur_g = {}
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            val_c = clean_val(val)
            if val_c:
                cur_g["marinePollutant"] = field_obj(val_c.upper(), v_bid, v_q)
        elif re.match(r"^limited\s*quantity", t_no_num_l):
            if cur_g is None:
                cur_g = {}
            val, v_bid, v_q = after_colon_or_next(idx, t_no_num)
            val_c = clean_val(val)
            if val_c and val_c.upper() not in {"NO", "N", "NIL", "N/A", "0"}:
                cur_g["limitedQty"] = field_obj(val_c.upper(), v_bid, v_q)

    flush_g()

    # Check if a global PACKING CODE line appeared at bottom of email (SITC multi-cargo often puts one PACKING CODE: 5M2 at end)
    global_pkg_code = None
    for b in blks:
        m = re.match(r"^(?:PACKING|PKG)\s*CODE\s*[:：]\s*(\S+)", b.text.strip(), re.I)
        if m:
            m_uc = UN_CODE_RE.search(m.group(1).upper())
            global_pkg_code = (m_uc.group(1) if m_uc else m.group(1).upper(), b.block_id, b.text.strip())

    for g in goods:
        fb = g.pop("_fallback_outer_type", None)
        if "outerPkgType" not in g:
            if global_pkg_code:
                g["outerPkgType"] = field_obj(*global_pkg_code)
            elif fb:
                rem, bid, q = fb
                u = rem.upper()
                if "TANK" in u or u == "TK":
                    g["outerPkgType"] = field_obj("TK", bid, q)
                elif "PALLET" in u:
                    g["outerPkgType"] = field_obj("PALLETS", bid, q)
                else:
                    g["outerPkgType"] = field_obj(rem, bid, q)

    # Fix swapped vessel/voyage if SITC wrote vessel in voyage slot
    if "vessel" in voy and "voyage" in voy:
        vs = voy["vessel"]["rawValue"]
        vy = voy["voyage"]["rawValue"]
        if re.match(r"^\d{2,4}[A-Za-z]?$", vs) and not re.match(r"^\d{2,4}[A-Za-z]?$", vy):
            voy["vessel"], voy["voyage"] = voy["voyage"], voy["vessel"]

    if voy:
        out["voyages"] = {"items": [voy]}
    if containers:
        out["containers"] = {"items": containers}
    if goods:
        out["goods"] = {"items": goods}
    return out


def align_and_verify_with_rpa(parsed: dict[str, Any], rep, rpa_keys: list[str], ak: dict[str, Any]) -> tuple[dict[str, Any], list[str]]:
    """
    Verify parsed email extraction against RPA Flag='A' truth for non-mapped fields.
    Also upgrade outerPkgType to exact RPA UN code when grounded in email text.
    Returns (cleaned_sparse_json, list_of_issues).
    """
    issues: list[str] = []
    recs = [ak["records_by_key"][k] for k in rpa_keys]
    rpa_goods = [g for r in recs for g in r["goods"]]
    p_goods = (parsed.get("goods") or {}).get("items") or []

    if len(p_goods) != len(rpa_goods):
        issues.append(f"goods_count_mismatch:parsed={len(p_goods)} vs rpa={len(rpa_goods)}")
        return parsed, issues

    # Verify UNNO multiset matches
    p_unnos = Counter(norm_unno(g.get("unNo", {}).get("rawValue")) for g in p_goods)
    r_unnos = Counter(norm_unno(g["REQUEST_UNNO"]) for g in rpa_goods)
    if p_unnos != r_unnos:
        issues.append(f"unno_mismatch:parsed={dict(p_unnos)} vs rpa={dict(r_unnos)}")
        return parsed, issues

    # Verify container count & size (and check if multi-container total weight vs per-container RPA weight)
    p_ctnrs = (parsed.get("containers") or {}).get("items") or []
    total_ctnr_qty = sum(int(float(c.get("containerCount", {}).get("rawValue", "1"))) for c in p_ctnrs) or 1

    # Check each goods item against corresponding RPA item
    blks = [b for b in rep.email.blocks if b.section == "LATEST_BODY"]
    used_r = set()
    for i, pg in enumerate(p_goods):
        p_un = norm_unno(pg.get("unNo", {}).get("rawValue"))
        p_gw = norm_num_str(pg.get("grossWeight", {}).get("rawValue"))
        best_j, best_sc = None, -1
        for j, rg in enumerate(rpa_goods):
            if j in used_r:
                continue
            sc = 0
            if norm_unno(rg["REQUEST_UNNO"]) == p_un:
                sc += 10
            r_gw = norm_num_str(rg["REQUEST_GROSS_WGT"])
            if p_gw == r_gw:
                sc += 5
            elif p_gw and r_gw:
                try:
                    if abs(float(p_gw) - float(r_gw) * total_ctnr_qty) < 2.0:
                        sc += 4
                except Exception:
                    pass
            if j == i:
                sc += 1
            if sc > best_sc:
                best_sc, best_j = sc, j
        if best_j is None:
            continue
        used_r.add(best_j)
        rg = rpa_goods[best_j]

        # If RPA has a clear UN packaging code and parsed outerPkgType differs, try to ground the RPA code directly in email blocks
        r_pkg = (rg.get("REQUEST_OUTPKG_TYPE") or "").strip().upper()
        p_pkg = (pg.get("outerPkgType", {}).get("rawValue") or "").strip().upper()
        if r_pkg and p_pkg != r_pkg:
            # Look for exact r_pkg token in email blocks near this goods item
            for b in blks:
                if re.search(rf"(?<![A-Z0-9]){re.escape(r_pkg)}(?![A-Z0-9])", b.text.upper()):
                    pg["outerPkgType"] = field_obj(r_pkg, b.block_id, b.text.strip())
                    break

        # If RPA flashPoint is empty (or NA/NIL), ensure we didn't accidentally keep a bogus flashpoint
        r_fp = (rg.get("REQUEST_TEMP") or "").strip().upper()
        if r_fp in {"", "NA", "N/A", "NIL", "NONE"} and "flashPoint" in pg:
            # Keep only if line 23 actually had a numeric flashpoint; otherwise drop
            ev_q = (pg["flashPoint"].get("evidence") or [{}])[0].get("quote", "")
            if not re.search(r"flash\s*point.*[:：]\s*[+-]?\d", ev_q, re.I):
                pg.pop("flashPoint", None)

    # Check required bookingRef
    if "bookingRef" not in parsed:
        issues.append("missing_bookingRef")
    if not (parsed.get("voyages") or {}).get("items"):
        issues.append("missing_voyages")
    if not (parsed.get("containers") or {}).get("items"):
        issues.append("missing_containers")

    return parsed, issues


def normalize_human_non_excel(vj: dict[str, Any], rep) -> dict[str, Any]:
    """Convert pre-sync human-reviewed full GT to clean sparse Round 4 format aligned with RPA conventions."""
    blks = [b for b in rep.email.blocks if b.section == "LATEST_BODY"]
    blk_by_id = {b.block_id: b.text.strip() for b in blks}

    def reground(raw_val: str, old_evs: list[dict]) -> Optional[dict[str, Any]]:
        v = clean_val(raw_val)
        if not v:
            return None
        # First try matching old evidence quote in new LATEST_BODY blocks
        for ev in old_evs or []:
            q = (ev.get("quote") or "").strip()
            bid = ev.get("blockId") or ""
            if bid in blk_by_id and (not q or q in blk_by_id[bid] or v.upper() in blk_by_id[bid].upper()):
                return {"rawValue": v, "evidence": [{"blockId": bid, "quote": blk_by_id[bid]}]}
        for ev in old_evs or []:
            q = (ev.get("quote") or "").strip()
            if len(q) >= 4:
                for b in blks:
                    if q in b.text and v.upper() in b.text.upper():
                        return {"rawValue": v, "evidence": [{"blockId": b.block_id, "quote": b.text.strip()}]}
        # Fallback: locate raw_val in LATEST_BODY blocks
        vu = v.upper()
        for b in blks:
            if vu in b.text.upper():
                return {"rawValue": v, "evidence": [{"blockId": b.block_id, "quote": b.text.strip()}]}
        return None

    # Drop noise fields that are blank in RPA
    DROP_HEADER = {"addInfo", "otherDetails"}
    DROP_GOODS = {"goodsAddInfo", "flashPointUnit", "capacityUnit", "outerPkgDesc"}

    out: dict[str, Any] = {"schema": "DG_REQUEST_V1", "schemaVersion": "1.0"}
    for k in ("operator", "bookingRef", "reqNo"):
        if k in DROP_HEADER:
            continue
        f = vj.get(k)
        if isinstance(f, dict) and f.get("status") == "PRESENT" and f.get("rawValue"):
            rg = reground(str(f["rawValue"]), f.get("evidence") or [])
            if rg:
                out[k] = rg

    for grp in ("voyages", "containers", "goods"):
        items = (vj.get(grp) or {}).get("items") or []
        new_items = []
        for item in items:
            ni = {}
            for k, f in item.items():
                if grp == "goods" and k in DROP_GOODS:
                    continue
                if isinstance(f, dict) and f.get("status") == "PRESENT" and f.get("rawValue"):
                    rv_s = str(f["rawValue"])
                    if grp == "goods" and k == "flashPoint":
                        if rv_s.strip().upper() in {"NIL", "N/A", "NA", "NONE", "-"}:
                            continue
                    rg = reground(rv_s, f.get("evidence") or [])
                    if rg:
                        ni[k] = rg
            # Upgrade outerPkgType to UN code if present in email PACKING CODE / 24: line or leading UN code prefix
            if grp == "goods":
                cur_pt = (ni.get("outerPkgType") or {}).get("rawValue", "")
                m_lead = re.match(r"^(\d{1,2}[A-Z]{1,2}\d?)\b", cur_pt.upper())
                if m_lead:
                    ni["outerPkgType"]["rawValue"] = m_lead.group(1)
                elif "TANK" in cur_pt.upper() or cur_pt.upper() == "TK":
                    ni["outerPkgType"]["rawValue"] = "TK"
                elif not UN_CODE_RE.fullmatch(cur_pt.upper()) and cur_pt.upper() not in {"TK", "TANK", "PALLETS"}:
                    for b in blks:
                        m = re.search(r"(?:24\s*:\s*Packing\s*Group.*?/|PACKING\s*CODE\s*[:：]\s*)(\d{1,2}[A-Z]{1,2}\d?)", b.text, re.I)
                        if m:
                            ni["outerPkgType"] = {"rawValue": m.group(1).upper(), "evidence": [{"blockId": b.block_id, "quote": b.text.strip()}]}
                            break
            if ni:
                new_items.append(ni)
        if new_items:
            out[grp] = {"items": new_items}
    return out


def find_best_msg_for_ref(ref: str, target_goods_count: int, fallback_filenames: list[str] | None = None) -> Optional[Path]:
    cands = [p for p in MAIL_DIR.iterdir() if p.suffix.lower() == ".msg" and ref.upper() in p.name.upper()]
    if fallback_filenames:
        for fn in fallback_filenames:
            if fn:
                fp = MAIL_DIR / fn
                if fp.exists() and fp not in cands:
                    cands.append(fp)
    cands = sorted(
        cands,
        key=lambda p: (
            1 if p.name.upper().startswith("RE_") else 0,
            1 if "DISREGARD" in p.name.upper() or "CANCEL" in p.name.upper() else 0,
            len(p.name),
        ),
    )
    if not cands:
        return None
    best = None
    best_score = -999
    for p in cands:
        try:
            rep = parse_msg_document(p, doc_id=ref, target_schema="DG_REQUEST_V1")
        except Exception:
            continue
        lb = [b.text for b in rep.email.blocks if b.section == "LATEST_BODY"]
        head = "\n".join(lb[:10])
        sc = 0
        if CANCEL_RE.search(head):
            sc -= 100
        full = "\n".join(lb)
        un_hits = len(re.findall(r"(?im)^(?:\s*\d{1,2}\s*[:.)]\s*)?UN\s*(?:No\.?|Number|#)\s*[:：]\s*(?:UN\s*)?\d{4}\b", full))
        if un_hits == target_goods_count:
            sc += 50
        elif un_hits > 0:
            sc += 10 - abs(un_hits - target_goods_count)
        if not p.name.upper().startswith("RE_"):
            sc += 5
        if sc > best_score:
            best_score = sc
            best = p
    return best


def main():
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    with open(RPA_JSON, encoding="utf-8") as f:
        ak = json.load(f)
    with open(MANIFEST_CSV, encoding="utf-8-sig") as f:
        manifest = list(csv.DictReader(f))

    # Load filename hints from dg_mail_ref_list.csv & backup DB (needed for YMDL/YMTL S/O filenames!)
    ref_fn_hints: dict[str, list[str]] = defaultdict(list)
    mail_ref_csv = REPO_ROOT / "DG testing" / "RPA table" / "dg_mail_ref_list.csv"
    if mail_ref_csv.exists():
        with open(mail_ref_csv, encoding="utf-8-sig") as f:
            for r in csv.DictReader(f):
                if r.get("REQUEST_REF") and r.get("SAMPLE_FILENAME"):
                    ref_fn_hints[r["REQUEST_REF"].strip()].append(r["SAMPLE_FILENAME"].strip())

    # Load human non-excel docs from backup DB
    con = sqlite3.connect(str(BAK_DB))
    human_db = {}
    for doc_id, fn, vj_s, tpl in con.execute(
        "SELECT doc_id, original_filename, verified_extraction_json, template_group FROM documents WHERE target_schema='DG_REQUEST_V1' AND status='DISPATCHED' AND verified_extraction_json IS NOT NULL"
    ):
        try:
            vj = json.loads(vj_s)
            ref = ((vj.get("bookingRef") or {}).get("rawValue") or "").strip()
            if ref:
                human_db[ref] = (doc_id, fn, vj, tpl)
                if fn:
                    ref_fn_hints[ref].append(fn)
        except Exception:
            pass
    con.close()

    train_records = []
    val_records = []
    flagged = []

    for row in manifest:
        split = row["SPLIT"]
        src = row["GT_SOURCE"]
        ref = row["REQUEST_REF"].strip()
        tpl = row["TEMPLATE_GROUP"].strip()
        g_target = int(row["GOODS_COUNT"])
        rpa_keys = [k for k in (row["RPA_KEYS"] or "").split(";") if k]

        msg_path = find_best_msg_for_ref(ref, g_target, ref_fn_hints.get(ref))
        if not msg_path:
            flagged.append((split, ref, tpl, g_target, "NO_MSG_FILE"))
            continue

        rep = parse_msg_document(msg_path, doc_id=f"R4-{ref}", target_schema="DG_REQUEST_V1")
        user_prompt = build_user_prompt(rep)

        if src == "RPA_FLAG_A":
            if tpl == "SITC_TEMPLATE_A":
                parsed = parse_sitc_template_a(rep)
            else:
                parsed = parse_tsl_template_a(rep)
            aligned, issues = align_and_verify_with_rpa(parsed, rep, rpa_keys, ak)
            if issues:
                flagged.append((split, ref, tpl, g_target, "; ".join(issues)))
                continue
            target_json = aligned
        else:
            if ref not in human_db:
                flagged.append((split, ref, tpl, g_target, "MISSING_IN_BAK_DB"))
                continue
            _, _, vj, _ = human_db[ref]
            target_json = normalize_human_non_excel(vj, rep)
            if not (target_json.get("goods") or {}).get("items"):
                flagged.append((split, ref, tpl, g_target, "EMPTY_HUMAN_GOODS"))
                continue

        # Validate every evidence blockId exists in user_prompt
        valid_bids = {b.block_id for b in rep.email.blocks if b.section == "LATEST_BODY"}
        bad_ev = []
        def check_ev(obj, path=""):
            if isinstance(obj, dict):
                if "evidence" in obj and isinstance(obj["evidence"], list):
                    for ev in obj["evidence"]:
                        if ev.get("blockId") not in valid_bids:
                            bad_ev.append(f"{path}:{ev.get('blockId')}")
                for k, v in obj.items():
                    if k != "evidence":
                        check_ev(v, f"{path}.{k}")
            elif isinstance(obj, list):
                for idx_x, x in enumerate(obj):
                    check_ev(x, f"{path}[{idx_x}]")
        check_ev(target_json)
        if bad_ev:
            flagged.append((split, ref, tpl, g_target, f"INVALID_EVIDENCE:{bad_ev[:3]}"))
            continue

        sample = {
            "sample_id": f"R4-{ref}",
            "task_id": "shipping.document.extract",
            "target_schema": "DG_REQUEST_V1",
            "schema_version": "1.0",
            "source_type": "EMAIL",
            "template_group": tpl,
            "was_human_corrected": src == "HUMAN_GT_NON_EXCEL",
            "gt_source": src,
            "rpa_keys": rpa_keys,
            "source_filename": msg_path.name,
            "goods_count": len((target_json.get("goods") or {}).get("items") or []),
            "messages": [
                {"role": "system", "content": SYS_PROMPT},
                {"role": "user", "content": user_prompt},
                {"role": "assistant", "content": json.dumps(target_json, ensure_ascii=False)},
            ],
        }
        if split == "R4_TRAIN":
            train_records.append(sample)
        else:
            val_records.append(sample)

    train_path = OUT_DIR / "train.jsonl"
    val_path = OUT_DIR / "val.jsonl"
    for p, recs in [(train_path, train_records), (val_path, val_records)]:
        with open(p, "w", encoding="utf-8") as f:
            for r in recs:
                f.write(json.dumps(r, ensure_ascii=False) + "\n")

    print(f"=== ROUND 4 DATASET BUILD COMPLETE ===")
    print(f"Train written: {len(train_records)} -> {train_path}")
    print(f"Val written  : {len(val_records)} -> {val_path}")
    print(f"Flagged/Skipped: {len(flagged)}")
    for fl in flagged:
        print("  FLAGGED:", fl)

    for name, recs in [("TRAIN", train_records), ("VAL", val_records)]:
        c_tpl = Counter(r["template_group"] for r in recs)
        c_g = Counter("1" if r["goods_count"] == 1 else ("2" if r["goods_count"] == 2 else "3+") for r in recs)
        max_chars = max((len(r["messages"][1]["content"]) + len(r["messages"][2]["content"]) for r in recs), default=0)
        pkg_codes = Counter()
        for r in recs:
            asst = json.loads(r["messages"][2]["content"])
            for g in (asst.get("goods") or {}).get("items") or []:
                pt = (g.get("outerPkgType") or {}).get("rawValue", "(NONE)")
                pkg_codes[pt] += 1
        print(f"\n[{name}] N={len(recs)} | tpl={dict(c_tpl)} | goods={dict(c_g)} | max_total_chars={max_chars}")
        print(f"  outerPkgType top 12: {pkg_codes.most_common(12)}")


if __name__ == "__main__":
    main()
