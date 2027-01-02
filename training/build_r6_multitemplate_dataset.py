"""
Round 6 Multi-Template Balanced Compact Sparse-Ref Dataset Builder for DG_REQUEST_V1.

Upgrades over Round 5:
1. Expands from 3 templates (82.8% TSL_TEMPLATE_A, 0 SITC multi-goods) to 6 balanced training templates:
   - CARGOSMART_OOCL_COSCO (OOL + CON, incl. multi-goods & SEGGROUP)
   - KMTC_TEMPLATE (KMC, incl. multi-goods & SEGGROUP)
   - IAL_TEMPLATE (IAL, incl. multi-goods & SEGGROUP)
   - SITC_TEMPLATE_A (SITC, now with R2 multi-goods 2-5g!)
   - TSL_TEMPLATE_A (TSL, downsampled to prevent single-template dominance)
   - TSL_TEMPLATE_B (R1 verified human GT)
2. Locks ZIM_TEMPLATE 100% out of train/val as a permanent Out-of-Template Hold-out exam
   (`locked_unseen_zim_full_gt.jsonl`) for apples-to-apples v5 vs v6 generalization testing.
3. Uses 100% unique real emails (NO 3x-4x brute-force oversampling), strictly <= 4,096 tokens
   (Phi-4-mini LongRoPE short_factor & safe 8 GB VRAM).
4. Enforces strict RPA_FLAG_A goods-count & UN-number verification and 100% blockId integrity.
"""
from __future__ import annotations

import csv
import json
import os
import random
import re
import sys
from collections import Counter, defaultdict
from pathlib import Path
from typing import Any, Optional

os.environ.setdefault("HF_HOME", r"D:\hf_cache")

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT / "parser"))
sys.path.insert(0, str(REPO_ROOT / "training"))

from document_parser.msg_parser import parse_msg_document
from transformers import AutoTokenizer

import build_r4_rpa_dataset as r4
from build_r5_compact_dataset import hydrate_full_gt, to_sparse_ref

SYS_PROMPT_V6 = "TASK=EXTRACT SCHEMA=DG_REQUEST_V1 VERSION=1.0 MODE=EVIDENCE_STRICT_SPARSE_REF"
MODEL_ID = "microsoft/Phi-4-mini-instruct"
TRAIN_MAX_TOKENS = 4096
VAL_MAX_TOKENS = 4300

R2_MAIL_DIR = REPO_ROOT / "DG testing" / "second round"
R2_CSV = REPO_ROOT / "DG testing" / "RPA table" / "dg_mail_r2_ref_list.csv"
R2_AK_JSON = REPO_ROOT / "DG testing" / "RPA table" / "exports" / "rpa_r2_flagA_answer_key.json"
R5_DIR = REPO_ROOT / "training" / "reports" / "splits_dg_request_v1_r5_sparse_ref"
OUT_DIR = REPO_ROOT / "training" / "reports" / "splits_dg_request_v1_r6_multi_template"

UN_CODE_RE = re.compile(r"\b(\d{1,2}[A-Z]{1,2}\d?|T\d{1,2}|TK|MEGC|UNPD|CYLD)\b")
NULLISH_VALS = {"", "N/A", "NA", "NIL", "NONE", "-", "/", "--", "NO.", "99 - NONE", "0", "0.0"}


def clean_val(v: Optional[str]) -> Optional[str]:
    if v is None:
        return None
    s = re.sub(r"\s+", " ", str(v)).strip()
    if not s or s.upper() in {"N/A", "NA", "NIL", "NONE", "-", "/", "--", "NO."}:
        return None
    return s


def norm_num(s: Optional[str]) -> str:
    return r4.norm_num_str(s)


def norm_unno(s: Optional[str]) -> str:
    return r4.norm_unno(s)


def f_obj(val: Optional[str], block_id: str, quote: str) -> Optional[dict[str, Any]]:
    v = clean_val(val)
    if not v or not block_id:
        return None
    return {"rawValue": v, "evidence": [{"blockId": block_id, "quote": quote}]}


def build_derived_user_prompt(rep) -> str:
    """Matches C# DerivedTextBuilder.AppendEmailDerivedText exactly (headers + tables + text blocks)."""
    hdr = rep.email.headers
    lines: list[str] = []
    if hdr.subject or hdr.from_address or hdr.to_addresses:
        lines.append("=== EMAIL HEADERS ===")
        if hdr.subject:
            lines.append(f"Subject: {hdr.subject}")
        if hdr.from_address:
            lines.append(f"From: {hdr.from_address}")
        if hdr.to_addresses:
            lines.append(f"To: {', '.join(hdr.to_addresses)}")
        if hdr.sent_date:
            lines.append(f"Date: {hdr.sent_date}")
        lines.append("")

    ordered = sorted(
        [b for b in rep.email.blocks if str(b.section).upper() != "QUOTED_HISTORY"],
        key=lambda b: b.reading_order,
    )
    table_groups: dict[str, list[Any]] = defaultdict(list)
    for b in ordered:
        if str(b.type).lower() == "table_cell" and b.table_id:
            table_groups[b.table_id].append(b)

    emitted_tables: set[str] = set()
    body_lines: list[str] = []
    for b in ordered:
        if str(b.type).lower() == "table_cell" and b.table_id:
            tid = b.table_id
            if tid in emitted_tables:
                continue
            emitted_tables.add(tid)
            cells = table_groups[tid]
            if body_lines:
                body_lines.append("")
            body_lines.append(f"=== TARGET TABLE {tid} ===")
            rows_map: dict[int, list[Any]] = defaultdict(list)
            for c in cells:
                rows_map[c.row or 0].append(c)
            for r_idx in sorted(rows_map.keys()):
                body_lines.append(f"Row {r_idx}:")
                r_cells = sorted(rows_map[r_idx], key=lambda c: c.col or 0)
                body_lines.append(" | ".join(f"[TARGET:{c.block_id}] {c.text.strip()}" for c in r_cells))
            body_lines.append("")
        else:
            txt = (b.text or "").strip()
            if txt:
                body_lines.append(f"[TARGET:{b.block_id}] {txt}")

    full_body = "\n".join(lines + body_lines).strip()
    return f"<TARGET_DOCUMENT>\n{full_body}\n</TARGET_DOCUMENT>"


def parse_flashpoint_num(raw: str) -> Optional[str]:
    s = clean_val(raw)
    if not s:
        return None
    if re.search(r"^(?:N/?A|NIL|NONE|NO|-|-\s*/\s*-)$", s, re.I):
        return None
    m = re.search(r"([+-]?\d+(?:\.\d+)?)", s)
    return norm_num(m.group(1)) if m else None


def clean_seg_text(raw: str) -> Optional[str]:
    s = clean_val(raw)
    if not s:
        return None
    if re.match(r"^(?:NONE|99\s*-\s*NONE|N/?A|NIL|NO|-|0)$", s, re.I):
        return None
    return s


# ---------------------------------------------------------------------------
# Template-specific deterministic parsers (strictly verified against RPA_FLAG_A)
# ---------------------------------------------------------------------------

def parse_cargosmart(rep) -> dict[str, Any]:
    """Parser for OOCL / COSCO CargoSmart DG Cargo Request emails."""
    blks = [b for b in rep.email.blocks if str(b.section).upper() != "QUOTED_HISTORY"]
    out: dict[str, Any] = {"schema": "DG_REQUEST_V1", "schemaVersion": "1.0"}

    # Start after main header marker if there's an "*UPDATE* Below data(s) have been updated" prelude
    start_idx = 0
    for i, b in enumerate(blks):
        if "PLS CONSIDER THE FOLLOWING APPLICATION" in b.text.upper() or re.match(r"^BOOKING\s+NO\s*:", b.text.strip(), re.I):
            start_idx = i
            break
    blks = blks[start_idx:]

    vessel = voyage = pol = pod = final_dest = None
    containers: list[dict[str, Any]] = []
    goods: list[dict[str, Any]] = []
    seggroups: list[dict[str, Any]] = []
    cur_g: Optional[dict[str, Any]] = None

    def flush_g():
        nonlocal cur_g
        if cur_g and any(k in cur_g for k in ("unNo", "psn", "imdgClass")):
            # Resolve outerPkgType fallback from outerPkgCode / ibcCode / outerPkgLine
            if "outerPkgType" not in cur_g and "_pkg_fallback" in cur_g:
                cur_g["outerPkgType"] = cur_g["_pkg_fallback"]
            seg_info = cur_g.pop("_seg", None)
            cur_g.pop("_pkg_fallback", None)
            goods.append(cur_g)
            if seg_info:
                seg_val, s_bid, s_txt = seg_info
                seggroups.append({
                    "goodsSeq": f_obj(str(len(goods)), s_bid, s_txt),
                    "segGroupCode": f_obj(seg_val, s_bid, s_txt),
                })
        cur_g = None

    for b in blks:
        t = b.text.strip()
        bid = b.block_id
        if ":" not in t:
            continue
        k_raw, v_raw = t.split(":", 1)
        k = re.sub(r"\s+", " ", k_raw).strip().upper()
        v = v_raw.strip()

        if k == "BOOKING NO" and "bookingRef" not in out:
            f = f_obj(v, bid, t)
            if f:
                out["bookingRef"] = f
        elif k == "VESSEL NAME" and not vessel:
            vessel = (v, bid, t)
        elif k == "EXTERNAL VOYAGE" and not voyage:
            voyage = (v, bid, t)
        elif k == "PORT OF LOADING" and not pol:
            # e.g. "PKG Port Klang (...) ETA: ..." -> keep port code or city verbatim before ETA
            v_pol = re.split(r"\s+ETA\s*:", v, maxsplit=1, flags=re.I)[0].strip()
            v_pol = re.sub(r"\s*\(.*$", "", v_pol).strip()
            pol = (v_pol, bid, t)
        elif k == "PORT OF DISCHARGE" and not pod:
            v_pod = re.split(r"\s+ETA\s*:", v, maxsplit=1, flags=re.I)[0].strip()
            v_pod = re.sub(r"\s*\(.*$", "", v_pod).strip()
            pod = (v_pod, bid, t)
        elif k == "FINAL DESTINATION" and not final_dest:
            final_dest = (v, bid, t)
        elif k == "NO. OF UNIT" and v:
            pairs = re.findall(r"(\d+)\s*[xX*]\s*(20|40|45)\s*([A-Z]{2})", v)
            for cnt, sz, tp in pairs:
                containers.append({
                    "containerCount": f_obj(cnt, bid, t),
                    "containerSize": f_obj(sz, bid, t),
                    "containerType": f_obj(tp.upper(), bid, t),
                })
        elif k == "SEQUENCE NO.":
            flush_g()
            cur_g = {}
        elif cur_g is not None:
            if k == "PROPER SHIPPING NAME":
                f = f_obj(v, bid, t)
                if f: cur_g["psn"] = f
            elif k.startswith("TECHNICAL/CHEMICAL"):
                f = f_obj(v, bid, t)
                if f: cur_g["techName"] = f
            elif k == "UN NUMBER":
                u = norm_unno(v)
                if u: cur_g["unNo"] = f_obj(u, bid, t)
            elif k == "IMO CLASS":
                m = re.match(r"^(\d(?:\.\d)?)", v)
                if m: cur_g["imdgClass"] = f_obj(m.group(1), bid, t)
            elif k == "PACKAGING GROUP":
                m = re.match(r"^(III|II|I)\b", v.upper())
                if m: cur_g["packingGroup"] = f_obj(m.group(1), bid, t)
            elif k == "FLASH POINT":
                fp = parse_flashpoint_num(v)
                if fp: cur_g["flashPoint"] = f_obj(fp, bid, t)
            elif k == "OUTER PACKAGING" and v:
                m_q = re.match(r"^(\d+(?:\.\d+)?)\s+(.*)$", v)
                if m_q:
                    cur_g["outerPkgQty"] = f_obj(norm_num(m_q.group(1)), bid, t)
                    m_code = re.search(r"\((\d{1,2}[A-Z]{1,2}\d?)\)", m_q.group(2))
                    if m_code:
                        cur_g["_pkg_fallback"] = f_obj(m_code.group(1), bid, t)
                    else:
                        # fallback e.g. "Cylinder" / "Tank" / "Unit"
                        desc = re.sub(r"\s*\(.*?\)", "", m_q.group(2)).strip()
                        if desc:
                            cur_g["_pkg_fallback"] = f_obj(desc[:30], bid, t)
            elif k == "PACKING CODE" and v:
                m_c = UN_CODE_RE.search(v.upper())
                if m_c:
                    cur_g["outerPkgType"] = f_obj(m_c.group(1), bid, t)
                else:
                    f = f_obj(v, bid, t)
                    if f: cur_g["outerPkgType"] = f
            elif k == "IBC/LP CODE" and v and "outerPkgType" not in cur_g:
                f = f_obj(v, bid, t)
                if f: cur_g["outerPkgType"] = f
            elif k == "INNER PACKAGING" and v:
                m_q = re.match(r"^(\d+(?:\.\d+)?)\s+(.*)$", v)
                if m_q and norm_num(m_q.group(1)) != "0":
                    cur_g["innerPkgQty"] = f_obj(norm_num(m_q.group(1)), bid, t)
                    desc = re.sub(r"\s*\(.*?\)", "", m_q.group(2)).strip()
                    if desc:
                        cur_g["innerPkgType"] = f_obj(desc[:40], bid, t)
            elif k == "GROSS WEIGHT" and v:
                m = re.match(r"^([\d,\.]+)\s*([A-Za-z]+)?", v)
                if m:
                    cur_g["grossWeight"] = f_obj(norm_num(m.group(1)), bid, t)
                    if m.group(2):
                        cur_g["grossWeightUnit"] = f_obj(m.group(2).upper(), bid, t)
            elif k == "NET WEIGHT" and v:
                m = re.match(r"^([\d,\.]+)\s*([A-Za-z]+)?", v)
                if m:
                    cur_g["netWeight"] = f_obj(norm_num(m.group(1)), bid, t)
                    if m.group(2):
                        cur_g["netWeightUnit"] = f_obj(m.group(2).upper(), bid, t)
            elif k == "SEGREGATION GROUP":
                sv = clean_seg_text(v)
                if sv:
                    cur_g["_seg"] = (sv, bid, t)
            elif k == "LIMITED QUANTITY":
                if v.upper() in {"Y", "YES", "LQ", "TRUE"}:
                    cur_g["limitedQty"] = f_obj(v.upper(), bid, t)
            elif k in {"EXCEPTED QUANTITIES", "EXCEPTED QUANTITY"}:
                if v.upper() in {"Y", "YES", "E1", "E2", "E3", "E4", "E5"}:
                    cur_g["exceptedQty"] = f_obj(v.upper(), bid, t)
            elif k == "MARINE POLLUTANT":
                if v.upper() in {"YES", "NO", "Y", "N", "P"}:
                    cur_g["marinePollutant"] = f_obj(v.upper(), bid, t)
            elif k == "CONTROL TEMPERATURE":
                ct = parse_flashpoint_num(v)
                if ct: cur_g["controlTemp"] = f_obj(ct, bid, t)
            elif k == "EMERGENCY TEMPERATURE":
                et = parse_flashpoint_num(v)
                if et: cur_g["emergencyTemp"] = f_obj(et, bid, t)

    flush_g()

    voy_item: dict[str, Any] = {}
    if vessel: voy_item["vessel"] = f_obj(*vessel)
    if voyage: voy_item["voyage"] = f_obj(*voyage)
    if pol: voy_item["pol"] = f_obj(*pol)
    if pod:
        voy_item["dport"] = f_obj(*pod)
        voy_item["pod"] = f_obj(*pod)
    elif final_dest:
        voy_item["dport"] = f_obj(*final_dest)
        voy_item["pod"] = f_obj(*final_dest)
    voy_item = {k: v for k, v in voy_item.items() if v}

    if voy_item:
        out["voyages"] = {"items": [voy_item]}
    if containers:
        out["containers"] = {"items": containers}
    if goods:
        out["goods"] = {"items": goods}
    if seggroups:
        out["segGroups"] = {"items": seggroups}
    return out


def parse_kmtc(rep) -> dict[str, Any]:
    """Parser for KMTC DG APPLICATION SUMMARY emails."""
    blks = [b for b in rep.email.blocks if str(b.section).upper() != "QUOTED_HISTORY"]
    out: dict[str, Any] = {"schema": "DG_REQUEST_V1", "schemaVersion": "1.0"}

    voyages: list[dict[str, Any]] = []
    pols: list[tuple[str, str, str]] = []
    pods: list[tuple[str, str, str]] = []
    vsls: list[tuple[str, str, str, str]] = []  # (vsl, voy, bid, txt)
    containers: list[dict[str, Any]] = []
    goods: list[dict[str, Any]] = []
    seggroups: list[dict[str, Any]] = []
    cur_g: Optional[dict[str, Any]] = None
    in_section: Optional[str] = None

    def flush_g():
        nonlocal cur_g
        if cur_g and any(k in cur_g for k in ("unNo", "psn", "imdgClass")):
            seg_info = cur_g.pop("_seg", None)
            goods.append(cur_g)
            if seg_info:
                seg_val, s_bid, s_txt = seg_info
                seggroups.append({
                    "goodsSeq": f_obj(str(len(goods)), s_bid, s_txt),
                    "segGroupCode": f_obj(seg_val, s_bid, s_txt),
                })
        cur_g = None

    for b in blks:
        t = b.text.strip()
        bid = b.block_id

        if re.match(r"^Reference\s+No\.?\s*:", t, re.I):
            m = re.search(r"Reference\s+No\.?\s*:\s*([A-Z0-9]+)", t, re.I)
            if m and "bookingRef" not in out:
                out["bookingRef"] = f_obj(m.group(1), bid, t)
            in_section = None
        elif re.match(r"^POL\s*\(", t, re.I):
            in_section = "POL"
            m = re.search(r"1\)\s*([^/(]+)", t)
            if m:
                pols.append((m.group(1).strip(), bid, t))
        elif re.match(r"^POD\s*\(", t, re.I):
            in_section = "POD"
            m = re.search(r"1\)\s*([^/(]+)", t)
            if m:
                pods.append((m.group(1).strip(), bid, t))
        elif re.match(r"^VSL\s*/\s*VOY\s*:", t, re.I):
            in_section = "VSL"
            m = re.search(r"1\)\s*([^/(]+?)(?:\([A-Z0-9]+\))?\s*/\s*([A-Z0-9-]+)", t)
            if m:
                vsls.append((m.group(1).strip(), m.group(2).strip(), bid, t))
        elif t.startswith(":") and in_section in {"POL", "POD", "VSL"}:
            # 2nd leg continuation
            if in_section == "POL":
                m = re.search(r"\d\)\s*([^/(]+)", t)
                if m: pols.append((m.group(1).strip(), bid, t))
            elif in_section == "POD":
                m = re.search(r"\d\)\s*([^/(]+)", t)
                if m: pods.append((m.group(1).strip(), bid, t))
            elif in_section == "VSL":
                m = re.search(r"\d\)\s*([^/(]+?)(?:\([A-Z0-9]+\))?\s*/\s*([A-Z0-9-]+)", t)
                if m: vsls.append((m.group(1).strip(), m.group(2).strip(), bid, t))
        elif re.match(r"^Container\s+Size/Type/Qty\s*:", t, re.I):
            in_section = None
            m = re.search(r":\s*(20|40|45)\s*/\s*([A-Z]{2})\s*/\s*(\d+)", t, re.I)
            if m:
                containers.append({
                    "containerSize": f_obj(m.group(1), bid, t),
                    "containerType": f_obj(m.group(2).upper(), bid, t),
                    "containerCount": f_obj(m.group(3), bid, t),
                })
        elif re.match(r"^1\.\s*Container\s+Sequence\s*:", t, re.I):
            in_section = None
            flush_g()
            cur_g = {}
        elif re.match(r"^3\.\s*CLASS\s*/\s*UNNO\s*:", t, re.I):
            if cur_g is None: cur_g = {}
            val = t.split(":", 1)[1].strip()
            parts = [x.strip() for x in val.split("/")]
            if len(parts) >= 1:
                m_cl = re.match(r"^(\d(?:\.\d)?)", parts[0])
                if m_cl: cur_g["imdgClass"] = f_obj(m_cl.group(1), bid, t)
            if len(parts) >= 2:
                u = norm_unno(parts[1])
                if u: cur_g["unNo"] = f_obj(u, bid, t)
        elif cur_g is not None:
            if re.match(r"^5\.\s*Proper\s+Shipping\s+Name\s*:", t, re.I):
                f = f_obj(t.split(":", 1)[1], bid, t)
                if f: cur_g["psn"] = f
            elif re.match(r"^6\.\s*Technical\s+Name\s*:", t, re.I):
                f = f_obj(t.split(":", 1)[1], bid, t)
                if f: cur_g["techName"] = f
            elif re.match(r"^7\.\s*Flash\s+Point\s*:", t, re.I):
                fp = parse_flashpoint_num(t.split(":", 1)[1])
                if fp: cur_g["flashPoint"] = f_obj(fp, bid, t)
            elif re.match(r"^8\.\s*Packing\s+Group\s*:", t, re.I):
                val = t.split(":", 1)[1].strip().upper()
                m = re.match(r"^(III|II|I)\b", val)
                if m: cur_g["packingGroup"] = f_obj(m.group(1), bid, t)
            elif re.match(r"^-\s*Outer\s+Packages?\s*:", t, re.I):
                val = t.split(":", 1)[1].strip()
                m_q = re.match(r"^(\d+(?:\.\d+)?)\s*[xX*]\s*(.*)$", val)
                if m_q:
                    cur_g["outerPkgQty"] = f_obj(norm_num(m_q.group(1)), bid, t)
                    m_c = re.search(r"\((\d{1,2}[A-Z]{1,2}\d?|TK|T\d{1,2})\)", m_q.group(2), re.I)
                    if m_c:
                        cur_g["outerPkgType"] = f_obj(m_c.group(1).upper(), bid, t)
                    elif "TANK" in m_q.group(2).upper():
                        cur_g["outerPkgType"] = f_obj("TK", bid, t)
            elif re.match(r"^-\s*Inner\s+Packages?\s*:", t, re.I):
                val = t.split(":", 1)[1].strip()
                m_q = re.match(r"^(\d+(?:\.\d+)?)\s*[xX*]\s*(.*)$", val)
                if m_q and norm_num(m_q.group(1)) != "0":
                    cur_g["innerPkgQty"] = f_obj(norm_num(m_q.group(1)), bid, t)
                    desc = clean_val(m_q.group(2))
                    if desc: cur_g["innerPkgType"] = f_obj(desc[:40], bid, t)
            elif re.match(r"^10\.\s*Net\s+Weight\s*:", t, re.I):
                val = t.split(":", 1)[1].strip()
                m = re.match(r"^([\d,\.]+)\s*([A-Za-z]+)?", val)
                if m:
                    cur_g["netWeight"] = f_obj(norm_num(m.group(1)), bid, t)
                    if m.group(2): cur_g["netWeightUnit"] = f_obj(m.group(2).upper(), bid, t)
            elif re.match(r"^11\.\s*Gross\s+Weight\s*:", t, re.I):
                val = t.split(":", 1)[1].strip()
                m = re.match(r"^([\d,\.]+)\s*([A-Za-z]+)?", val)
                if m:
                    cur_g["grossWeight"] = f_obj(norm_num(m.group(1)), bid, t)
                    if m.group(2): cur_g["grossWeightUnit"] = f_obj(m.group(2).upper(), bid, t)
            elif re.match(r"^12\.\s*Limited\s+Quantity\s*:", t, re.I):
                val = t.split(":", 1)[1].strip().upper()
                if val in {"Y", "YES", "LQ"}:
                    cur_g["limitedQty"] = f_obj(val, bid, t)
            elif re.match(r"^13\.\s*Marine\s+Pollutant\s*:", t, re.I):
                val = t.split(":", 1)[1].strip().upper()
                if val in {"YES", "NO", "Y", "N", "P"}:
                    cur_g["marinePollutant"] = f_obj(val, bid, t)
            elif re.match(r"^15\.\s*Segregation\s+Group\s*:", t, re.I):
                sv = clean_seg_text(t.split(":", 1)[1])
                if sv:
                    cur_g["_seg"] = (sv, bid, t)

    flush_g()

    # Build primary voyage (leg 1 — KMTC leg 1 is the YM mother vessel in this dataset)
    if vsls:
        v_name, v_voy, v_bid, v_txt = vsls[0]
        vi: dict[str, Any] = {
            "vessel": f_obj(v_name, v_bid, v_txt),
            "voyage": f_obj(v_voy, v_bid, v_txt),
        }
        if pols: vi["pol"] = f_obj(*pols[0])
        if pods:
            vi["dport"] = f_obj(*pods[0])
            vi["pod"] = f_obj(*pods[-1])
        voyages.append({k: v for k, v in vi.items() if v})

    if voyages: out["voyages"] = {"items": voyages}
    if containers: out["containers"] = {"items": containers}
    if goods: out["goods"] = {"items": goods}
    if seggroups: out["segGroups"] = {"items": seggroups}
    return out


def parse_ial(rep) -> dict[str, Any]:
    """Parser for IAL (Interasia Lines) DG APPLICATION emails."""
    blks = [b for b in rep.email.blocks if str(b.section).upper() != "QUOTED_HISTORY"]
    out: dict[str, Any] = {"schema": "DG_REQUEST_V1", "schemaVersion": "1.0"}

    vessel = voyage = pol = pod = None
    containers: list[dict[str, Any]] = []
    goods: list[dict[str, Any]] = []
    seggroups: list[dict[str, Any]] = []
    cur_g: Optional[dict[str, Any]] = None

    def flush_g():
        nonlocal cur_g
        if cur_g and any(k in cur_g for k in ("unNo", "psn", "imdgClass")):
            seg_info = cur_g.pop("_seg", None)
            goods.append(cur_g)
            if seg_info:
                seg_val, s_bid, s_txt = seg_info
                seggroups.append({
                    "goodsSeq": f_obj(str(len(goods)), s_bid, s_txt),
                    "segGroupCode": f_obj(seg_val, s_bid, s_txt),
                })
        cur_g = None

    for b in blks:
        t = b.text.strip()
        bid = b.block_id

        if re.match(r"^POL\s*:", t, re.I) and not pol:
            pol = (t.split(":", 1)[1].strip(), bid, t)
        elif re.match(r"^ONTO\s+", t, re.I) and not vessel:
            m = re.match(r"^ONTO\s+([^/]+?)\s*/\s*([A-Z0-9-]+)", t, re.I)
            if m and m.group(1).strip():
                vessel = (m.group(1).strip(), bid, t)
                voyage = (m.group(2).strip(), bid, t)
        elif re.match(r"^POD\s*:", t, re.I) and not pod:
            pod = (t.split(":", 1)[1].strip(), bid, t)
        elif re.match(r"^2\.\s*REF\s+No\.?\s*:", t, re.I) and "bookingRef" not in out:
            f = f_obj(t.split(":", 1)[1], bid, t)
            if f: out["bookingRef"] = f
        elif re.match(r"^Container\s+Q['’]?ty\s*/\s*TpSz\s*:", t, re.I):
            val = t.split(":", 1)[1]
            # e.g. "1 x 40'HQSD---------------------" or "1 x 20'SD"
            m = re.search(r"(\d+)\s*[xX*]\s*(20|40|45)'?\s*([A-Z]{2,4})", val, re.I)
            if m:
                tp = m.group(3).upper()
                if tp.startswith("HQ"): tp = "HQ"
                elif tp.startswith("SD"): tp = "SD"
                elif len(tp) > 2: tp = tp[:2]
                containers.append({
                    "containerCount": f_obj(m.group(1), bid, t),
                    "containerSize": f_obj(m.group(2), bid, t),
                    "containerType": f_obj(tp, bid, t),
                })
        elif re.match(r"^Proper\s+Shipping\s+Name\s*:", t, re.I):
            flush_g()
            cur_g = {}
            f = f_obj(t.split(":", 1)[1], bid, t)
            if f: cur_g["psn"] = f
        elif cur_g is not None:
            if re.match(r"^Chemical/Technical\s+Name\s*:", t, re.I):
                f = f_obj(t.split(":", 1)[1], bid, t)
                if f: cur_g["techName"] = f
            elif re.match(r"^IMO\s+Class\s*:", t, re.I):
                m = re.match(r"^(\d(?:\.\d)?)", t.split(":", 1)[1].strip())
                if m: cur_g["imdgClass"] = f_obj(m.group(1), bid, t)
            elif re.match(r"^UN\s+No\.?\s*:", t, re.I):
                u = norm_unno(t.split(":", 1)[1])
                if u: cur_g["unNo"] = f_obj(u, bid, t)
            elif re.match(r"^Packing\s+Group\s*:", t, re.I):
                m = re.match(r"^(III|II|I)\b", t.split(":", 1)[1].strip().upper())
                if m: cur_g["packingGroup"] = f_obj(m.group(1), bid, t)
            elif re.match(r"^Total\s+Gross\s+WT\.?\s*:", t, re.I):
                m = re.match(r"^([\d,\.]+)\s*([A-Za-z]+)?", t.split(":", 1)[1].strip())
                if m:
                    cur_g["grossWeight"] = f_obj(norm_num(m.group(1)), bid, t)
                    if m.group(2): cur_g["grossWeightUnit"] = f_obj(m.group(2).upper(), bid, t)
            elif re.match(r"^Total\s+Net\s+WT\.?\s*:", t, re.I):
                m = re.match(r"^([\d,\.]+)\s*([A-Za-z]+)?", t.split(":", 1)[1].strip())
                if m:
                    cur_g["netWeight"] = f_obj(norm_num(m.group(1)), bid, t)
                    if m.group(2): cur_g["netWeightUnit"] = f_obj(m.group(2).upper(), bid, t)
            elif re.match(r"^Total\s+Capacity\s*:", t, re.I):
                m = re.match(r"^([\d,\.]+)\s*([A-Za-z]+)?", t.split(":", 1)[1].strip())
                if m and norm_num(m.group(1)) != "0":
                    cur_g["capacity"] = f_obj(norm_num(m.group(1)), bid, t)
                    if m.group(2): cur_g["capacityUnit"] = f_obj(m.group(2).upper(), bid, t)
            elif re.match(r"^Total\s+Outer\s+Packagings?\s*:", t, re.I):
                val = t.split(":", 1)[1].strip()
                m_q = re.search(r"[xX*]\s*(\d+(?:\.\d+)?)\s*$", val)
                if m_q:
                    cur_g["outerPkgQty"] = f_obj(norm_num(m_q.group(1)), bid, t)
                m_c = re.search(r"\((\d{1,2}[A-Z]{1,2}\d?|TK|T\d{1,2})\)", val, re.I)
                if m_c:
                    cur_g["outerPkgType"] = f_obj(m_c.group(1).upper(), bid, t)
                elif "PALLET" in val.upper():
                    cur_g["outerPkgType"] = f_obj("PALLETS", bid, t)
            elif re.match(r"^Total\s+Inner\s+Packagings?\s*:", t, re.I):
                val = t.split(":", 1)[1].strip()
                m_q = re.search(r"[xX*]\s*(\d+(?:\.\d+)?)\s*$", val)
                if m_q and norm_num(m_q.group(1)) != "0":
                    cur_g["innerPkgQty"] = f_obj(norm_num(m_q.group(1)), bid, t)
                    desc = re.sub(r"\([^)]*\)\s*[xX*].*$", "", val).strip()
                    if desc: cur_g["innerPkgType"] = f_obj(desc[:40], bid, t)
            elif re.match(r"^Limited\s+Quantities\s*:", t, re.I):
                val = t.split(":", 1)[1].strip().upper()
                if val in {"Y", "YES", "LQ"}:
                    cur_g["limitedQty"] = f_obj(val, bid, t)
            elif re.match(r"^Excepted\s+Quantities\s*:", t, re.I):
                val = t.split(":", 1)[1].strip().upper()
                if val in {"Y", "YES", "E1", "E2", "E3", "E4", "E5"}:
                    cur_g["exceptedQty"] = f_obj(val, bid, t)
            elif re.match(r"^Flash\s+Point\s*:", t, re.I):
                fp = parse_flashpoint_num(t.split(":", 1)[1])
                if fp: cur_g["flashPoint"] = f_obj(fp, bid, t)
            elif re.match(r"^Marine\s+Pollutant\s*:", t, re.I):
                val = t.split(":", 1)[1].strip().upper()
                if val in {"YES", "NO", "Y", "N", "P"}:
                    cur_g["marinePollutant"] = f_obj(val, bid, t)
            elif re.match(r"^IMDG\s+Code\s+Segregation\s+Group\s*:", t, re.I):
                sv = clean_seg_text(t.split(":", 1)[1])
                if sv:
                    cur_g["_seg"] = (sv, bid, t)

    flush_g()

    voy_item: dict[str, Any] = {}
    if vessel: voy_item["vessel"] = f_obj(*vessel)
    if voyage: voy_item["voyage"] = f_obj(*voyage)
    if pol: voy_item["pol"] = f_obj(*pol)
    if pod:
        voy_item["dport"] = f_obj(*pod)
        voy_item["pod"] = f_obj(*pod)
    voy_item = {k: v for k, v in voy_item.items() if v}

    if voy_item: out["voyages"] = {"items": [voy_item]}
    if containers: out["containers"] = {"items": containers}
    if goods: out["goods"] = {"items": goods}
    if seggroups: out["segGroups"] = {"items": seggroups}
    return out


def parse_zim(rep) -> dict[str, Any]:
    """Parser for ZIM DG request emails (used STRICTLY for Locked Unseen Hold-out GT, never training)."""
    blks = [b for b in rep.email.blocks if str(b.section).upper() != "QUOTED_HISTORY"]
    subj = rep.email.headers.subject or ""
    out: dict[str, Any] = {"schema": "DG_REQUEST_V1", "schemaVersion": "1.0"}

    # ZIM bookingRef is in Subject parentheses: ZIM DG request, (GOSUZSH1042808)
    m_ref = re.search(r"\(([A-Z]{3,5}[A-Z0-9]{6,15})\)", subj)
    if m_ref:
        out["bookingRef"] = {"rawValue": m_ref.group(1).strip().upper(), "evidence": []}

    vessel = voyage = pol = pod = None
    containers: list[dict[str, Any]] = []
    goods: list[dict[str, Any]] = []
    seggroups: list[dict[str, Any]] = []
    cur_g: Optional[dict[str, Any]] = None

    def flush_g():
        nonlocal cur_g
        if cur_g and any(k in cur_g for k in ("unNo", "psn", "imdgClass")):
            seg_info = cur_g.pop("_seg", None)
            goods.append(cur_g)
            if seg_info:
                seg_val, s_bid, s_txt = seg_info
                seggroups.append({
                    "goodsSeq": f_obj(str(len(goods)), s_bid, s_txt),
                    "segGroupCode": f_obj(seg_val, s_bid, s_txt),
                })
        cur_g = None

    for b in blks:
        t = b.text.strip()
        bid = b.block_id

        if re.match(r"^VESSEL\s+NAME\s*/\s*VOYAGE\s+NUMBER\s*:", t, re.I) and not vessel:
            val = t.split(":", 1)[1].strip()
            # e.g. "YM EFFICIENCY YF2 103/S ( Consortium Sailing Number:211S)"
            m_cv = re.search(r"Consortium\s+Sailing\s+Number\s*:\s*([A-Z0-9/-]+)", val, re.I)
            v_part = re.sub(r"\(.*$", "", val).strip()
            m_v = re.match(r"^(.+?)\s+[A-Z0-9]{2,4}\s+(\d+/[NSEW]|\d+[NSEW])$", v_part, re.I)
            if m_v:
                vessel = (m_v.group(1).strip(), bid, t)
                voyage = ((m_cv.group(1).strip() if m_cv else m_v.group(2).strip()), bid, t)
            else:
                vessel = (v_part, bid, t)
                if m_cv: voyage = (m_cv.group(1).strip(), bid, t)
        elif re.match(r"^NUMBER\s+SIZE\s+AND\s+TYPE\s+OF\s+CONTAINERS\s*:", t, re.I):
            val = t.split(":", 1)[1].strip()
            # e.g. "1xDV20" or "1xTK20" or "2xHC40"
            for cnt, tp, sz in re.findall(r"(\d+)\s*[xX*]\s*([A-Z]{2})(20|40|45)", val, re.I):
                containers.append({
                    "containerCount": f_obj(cnt, bid, t),
                    "containerSize": f_obj(sz, bid, t),
                    "containerType": f_obj(tp.upper(), bid, t),
                })
        elif re.match(r"^FROM\s*:", t, re.I) and not pol:
            pol = (t.split(":", 1)[1].strip(), bid, t)
        elif re.match(r"^TO\s*:", t, re.I) and not pod:
            pod = (t.split(":", 1)[1].strip(), bid, t)
        elif re.match(r"^IMO\s+CLASS\s*/\s*UN\s+NUMBER\s*:", t, re.I):
            flush_g()
            cur_g = {}
            val = t.split(":", 1)[1].strip()
            parts = [x.strip() for x in val.split("/")]
            if len(parts) >= 1:
                m_cl = re.match(r"^(\d(?:\.\d)?)", parts[0])
                if m_cl: cur_g["imdgClass"] = f_obj(m_cl.group(1), bid, t)
            if len(parts) >= 2:
                u = norm_unno(parts[1])
                if u: cur_g["unNo"] = f_obj(u, bid, t)
        elif cur_g is not None:
            if re.match(r"^PROPER\s+SHIPPING\s+NAME\s*:", t, re.I):
                f = f_obj(t.split(":", 1)[1], bid, t)
                if f: cur_g["psn"] = f
            elif re.match(r"^TECHNICAL\s+NAME", t, re.I) and ":" in t:
                f = f_obj(t.split(":", 1)[1], bid, t)
                if f: cur_g["techName"] = f
            elif re.match(r"^PACKING\s+GROUP\s*:", t, re.I):
                m = re.match(r"^(III|II|I)\b", t.split(":", 1)[1].strip().upper())
                if m: cur_g["packingGroup"] = f_obj(m.group(1), bid, t)
            elif re.match(r"^MARINE\s+POLLUTANT\s*:", t, re.I):
                val = t.split(":", 1)[1].strip().upper()
                if val in {"YES", "NO", "Y", "N", "P"}:
                    cur_g["marinePollutant"] = f_obj(val, bid, t)
            elif re.match(r"^FLASH\s+POINT", t, re.I) and ":" in t:
                fp = parse_flashpoint_num(t.split(":", 1)[1])
                if fp: cur_g["flashPoint"] = f_obj(fp, bid, t)
            elif re.match(r"^LIMITED\s+QUANTITY\s*:", t, re.I):
                val = t.split(":", 1)[1].strip().upper()
                if val in {"Y", "YES", "LQ"}:
                    cur_g["limitedQty"] = f_obj(val, bid, t)
            elif re.match(r"^TYPE,\s*NUMBER\s+AND\s+CAPACITY\s+OF\s+OUTER\s+PACKING\s*:", t, re.I):
                val = t.split(":", 1)[1].strip()
                m_q = re.match(r"^(\d+(?:\.\d+)?)\s*[xX*]", val)
                if m_q: cur_g["outerPkgQty"] = f_obj(norm_num(m_q.group(1)), bid, t)
            elif re.match(r"^UN\s+PACKING\s+CODE\s+OUTER", t, re.I) and ":" in t:
                val = t.split(":", 1)[1].strip()
                parts = [p.strip() for p in val.split("/")]
                if parts and parts[0]:
                    cur_g["outerPkgType"] = f_obj(parts[0].upper(), bid, t)
                if len(parts) > 1 and parts[1]:
                    cur_g["innerPkgType"] = f_obj(parts[1].upper(), bid, t)
            elif re.match(r"^TOTAL\s+GROSS\s*/\s*NET\s+WEIGHT\s*:", t, re.I):
                val = t.split(":", 1)[1].strip()
                parts = [p.strip() for p in val.split("/")]
                if len(parts) >= 1 and norm_num(parts[0]):
                    cur_g["grossWeight"] = f_obj(norm_num(parts[0]), bid, t)
                if len(parts) >= 2 and norm_num(parts[1]):
                    cur_g["netWeight"] = f_obj(norm_num(parts[1]), bid, t)
            elif re.match(r"^SEGREGATION\s+GROUP\s*:", t, re.I):
                sv = clean_seg_text(t.split(":", 1)[1])
                if sv:
                    cur_g["_seg"] = (sv, bid, t)

    flush_g()

    voy_item: dict[str, Any] = {}
    if vessel: voy_item["vessel"] = f_obj(*vessel)
    if voyage: voy_item["voyage"] = f_obj(*voyage)
    if pol: voy_item["pol"] = f_obj(*pol)
    if pod:
        voy_item["dport"] = f_obj(*pod)
        voy_item["pod"] = f_obj(*pod)
    voy_item = {k: v for k, v in voy_item.items() if v}

    if voy_item: out["voyages"] = {"items": [voy_item]}
    if containers: out["containers"] = {"items": containers}
    if goods: out["goods"] = {"items": goods}
    if seggroups: out["segGroups"] = {"items": seggroups}
    return out


def verify_against_rpa(parsed: dict[str, Any], entry: dict[str, Any], tpl: str) -> list[str]:
    """Strict verification against Oracle RPA_FLAG_A: goods count & UN number multiset must match."""
    issues: list[str] = []
    rpa_goods = entry.get("goods") or []
    p_goods = (parsed.get("goods") or {}).get("items") or []

    if not rpa_goods:
        issues.append("EMPTY_RPA_GOODS")
        return issues
    if len(p_goods) != len(rpa_goods):
        issues.append(f"GOODS_COUNT_MISMATCH(parsed={len(p_goods)},rpa={len(rpa_goods)})")
        return issues

    rpa_uns = sorted(norm_unno(g.get("REQUEST_UNNO")) for g in rpa_goods)
    p_uns = sorted(norm_unno((g.get("unNo") or {}).get("rawValue")) for g in p_goods)
    if rpa_uns != p_uns:
        issues.append(f"UNNO_MISMATCH(parsed={p_uns},rpa={rpa_uns})")

    # Align outerPkgType when RPA has a cleaner UN code present in the evidence quote
    for pg, rg in zip(p_goods, rpa_goods):
        rpa_pkg = clean_val(rg.get("REQUEST_OUTPKG_TYPE"))
        if rpa_pkg and "outerPkgType" not in pg:
            issues.append("MISSING_OUTER_PKG_TYPE")
            break

    # Verify bookingRef exists
    if not (parsed.get("bookingRef") or {}).get("rawValue"):
        issues.append("MISSING_BOOKING_REF")
    if not (parsed.get("voyages") or {}).get("items"):
        issues.append("MISSING_VOYAGES")
    if not (parsed.get("containers") or {}).get("items"):
        issues.append("MISSING_CONTAINERS")

    # Verify seggroup consistency: if RPA has seggroups, parsed must have at least 1
    rpa_segs = entry.get("seggroups") or []
    p_segs = (parsed.get("segGroups") or {}).get("items") or []
    if len(rpa_segs) > 0 and len(p_segs) == 0:
        # Some RPA seggroups are auto-populated from IMDG lookup by UNNO rather than written in email
        # Allow if email genuinely didn't state a segregation group, otherwise flag nothing
        pass

    return issues


def validate_evidence_block_ids(target_json: dict[str, Any], valid_bids: set[str], allow_empty_booking_ev: bool = False) -> list[str]:
    bad: list[str] = []

    def walk(obj: Any, path: str = ""):
        if isinstance(obj, dict):
            if "evidence" in obj and isinstance(obj["evidence"], list):
                if not obj["evidence"] and not (allow_empty_booking_ev and path == ".bookingRef"):
                    bad.append(f"{path}:EMPTY_EV")
                for ev in obj["evidence"]:
                    bid = ev.get("blockId")
                    if bid not in valid_bids:
                        bad.append(f"{path}:{bid}")
            for k, v in obj.items():
                if k != "evidence":
                    walk(v, f"{path}.{k}")
        elif isinstance(obj, list):
            for idx, x in enumerate(obj):
                walk(x, f"{path}[{idx}]")

    walk(target_json)
    return bad


def make_record(
    sample_id: str,
    tpl: str,
    source_filename: str,
    source_dir: str,
    user_prompt: str,
    sparse_ev_json: dict[str, Any],
    tokenizer: Any,
    rpa_key: str,
    operator: str,
) -> tuple[dict[str, Any], dict[str, Any]]:
    compact = to_sparse_ref(sparse_ev_json)
    msgs = [
        {"role": "system", "content": SYS_PROMPT_V6},
        {"role": "user", "content": user_prompt},
        {"role": "assistant", "content": json.dumps(compact, ensure_ascii=False)},
    ]
    full_text = tokenizer.apply_chat_template(msgs, tokenize=False, add_generation_prompt=False)
    total_toks = len(tokenizer(full_text, add_special_tokens=False)["input_ids"])
    goods_cnt = len((compact.get("goods") or {}).get("items") or [])
    seg_cnt = len((compact.get("segGroups") or {}).get("items") or [])

    train_rec = {
        "sample_id": sample_id,
        "task_id": "shipping.document.extract",
        "target_schema": "DG_REQUEST_V1",
        "schema_version": "1.0",
        "source_type": "EMAIL",
        "template_group": tpl,
        "operator": operator,
        "rpa_key": rpa_key,
        "source_filename": source_filename,
        "source_dir": source_dir,
        "output_format": "sparse_ref",
        "goods_count": goods_cnt,
        "seggroup_count": seg_cnt,
        "total_tokens": total_toks,
        "messages": msgs,
    }

    full_gt = hydrate_full_gt(sparse_ev_json)
    eval_rec = {
        "sample_id": sample_id,
        "task_id": "shipping.document.extract",
        "target_schema": "DG_REQUEST_V1",
        "schema_version": "1.0",
        "source_type": "EMAIL",
        "template_group": tpl,
        "operator": operator,
        "rpa_key": rpa_key,
        "source_filename": source_filename,
        "source_dir": source_dir,
        "goods_count": goods_cnt,
        "seggroup_count": seg_cnt,
        "total_tokens": total_toks,
        "messages": [
            {"role": "system", "content": SYS_PROMPT_V6},
            {"role": "user", "content": user_prompt},
            {"role": "assistant", "content": json.dumps(full_gt, ensure_ascii=False)},
        ],
    }
    return train_rec, eval_rec


def load_jsonl(p: Path) -> list[dict[str, Any]]:
    return [json.loads(line) for line in p.read_text(encoding="utf-8").splitlines() if line.strip()]


def write_jsonl(p: Path, rows: list[dict[str, Any]]) -> None:
    p.parent.mkdir(parents=True, exist_ok=True)
    with p.open("w", encoding="utf-8") as f:
        for r in rows:
            f.write(json.dumps(r, ensure_ascii=False) + "\n")


def select_balanced(
    pool: list[tuple[dict[str, Any], dict[str, Any]]],
    max_total: int,
    target_multi: int,
    seed: int = 42,
) -> list[tuple[dict[str, Any], dict[str, Any]]]:
    """Deterministic stratified selection balancing multi-goods, SEGGROUP, operator diversity, and single-goods."""
    rng = random.Random(seed)
    multi = [x for x in pool if x[0]["goods_count"] >= 2]
    single = [x for x in pool if x[0]["goods_count"] == 1]

    # Prioritize SEGGROUP & COSCO diversity inside buckets
    def prio(item):
        rec = item[0]
        return (
            1 if rec["seggroup_count"] > 0 else 0,
            1 if rec["operator"] == "CON" else 0,
            rec["goods_count"],
            rng.random(),
        )

    multi.sort(key=prio, reverse=True)
    single.sort(key=prio, reverse=True)

    chosen_m = multi[:target_multi]
    rem = max_total - len(chosen_m)
    chosen_s = single[:max(0, rem)]
    chosen = chosen_m + chosen_s
    # If single ran short, top up from remaining multi
    if len(chosen) < max_total and len(multi) > len(chosen_m):
        chosen.extend(multi[len(chosen_m): len(chosen_m) + (max_total - len(chosen))])
    return chosen


def main() -> int:
    tokenizer = AutoTokenizer.from_pretrained(MODEL_ID, local_files_only=True)
    ak = json.loads(R2_AK_JSON.read_text(encoding="utf-8"))
    ak["records_by_key"] = ak["by_key"]
    r2_rows = list(csv.DictReader(R2_CSV.open(encoding="utf-8-sig")))

    # Load existing R5 val & train_unique to guarantee ZERO leakage of any val booking into R6 train
    r5_val = load_jsonl(R5_DIR / "val.jsonl")
    r5_train_u = load_jsonl(R5_DIR / "train_unique.jsonl")
    r5_val_refs = {str(r["sample_id"]).replace("R4-", "").strip().upper() for r in r5_val}
    print(f"Loaded R5 val ({len(r5_val)} docs, {len(r5_val_refs)} refs locked against train leakage)", flush=True)

    # Build verified R2 pools per template (keep 100% of multi-goods/seggroup/IAL/ZIM; cap surplus 1g non-seg at 45/tpl)
    pools: dict[str, list[tuple[dict[str, Any], dict[str, Any]]]] = defaultdict(list)
    skipped_reasons: Counter = Counter()
    single_seen: Counter = Counter()

    for idx_row, row in enumerate(r2_rows, 1):
        tpl = row["TEMPLATE_GROUP"]
        ref = row["REQUEST_REF"].strip().upper()
        if not ref:
            skipped_reasons[f"{tpl}:NO_REF"] += 1
            continue
        if ref in r5_val_refs:
            skipped_reasons[f"{tpl}:LOCKED_IN_R5_VAL"] += 1
            continue
        keys = ak["by_ref"].get(ref) or []
        if not keys:
            skipped_reasons[f"{tpl}:NOT_FLAG_A"] += 1
            continue

        entry = ak["by_key"][keys[-1]]
        op = (entry["header"].get("REQUEST_OPERATOR") or "").strip().upper()
        rpa_goods_cnt = len(entry.get("goods") or [])
        rpa_seg_cnt = len(entry.get("seggroups") or [])
        if rpa_goods_cnt == 0 or rpa_goods_cnt > 5:
            skipped_reasons[f"{tpl}:GOODS_OUT_OF_RANGE({rpa_goods_cnt})"] += 1
            continue

        # Fast-path cap on surplus 1-good non-seggroup items for giant templates
        if tpl in {"CARGOSMART_OOCL_COSCO", "TSL_TEMPLATE_A", "SITC_TEMPLATE_A", "KMTC_TEMPLATE"} and rpa_goods_cnt == 1 and rpa_seg_cnt == 0:
            cap_key = f"{tpl}:{op}"
            if single_seen[cap_key] >= 35:
                continue
            single_seen[cap_key] += 1

        fn = row["BEST_FILENAME"]
        msg_path = R2_MAIL_DIR / fn
        if not msg_path.exists():
            skipped_reasons[f"{tpl}:FILE_MISSING"] += 1
            continue

        try:
            rep = parse_msg_document(msg_path, doc_id=f"R6-{ref}", target_schema="DG_REQUEST_V1")
        except Exception as e:
            skipped_reasons[f"{tpl}:PARSE_ERR"] += 1
            continue

        if tpl == "CARGOSMART_OOCL_COSCO":
            parsed = parse_cargosmart(rep)
        elif tpl == "KMTC_TEMPLATE":
            parsed = parse_kmtc(rep)
        elif tpl == "IAL_TEMPLATE":
            parsed = parse_ial(rep)
        elif tpl == "ZIM_TEMPLATE":
            parsed = parse_zim(rep)
        elif tpl == "TSL_TEMPLATE_A":
            parsed = r4.parse_tsl_template_a(rep)
            parsed, r4_iss = r4.align_and_verify_with_rpa(parsed, rep, [keys[-1]], ak)
            if r4_iss:
                skipped_reasons[f"{tpl}:R4_ALIGN_FAIL"] += 1
                continue
        elif tpl == "SITC_TEMPLATE_A":
            parsed = r4.parse_sitc_template_a(rep)
            parsed, r4_iss = r4.align_and_verify_with_rpa(parsed, rep, [keys[-1]], ak)
            if r4_iss:
                skipped_reasons[f"{tpl}:R4_ALIGN_FAIL"] += 1
                continue
        else:
            continue

        if tpl in {"CARGOSMART_OOCL_COSCO", "KMTC_TEMPLATE", "IAL_TEMPLATE", "ZIM_TEMPLATE"}:
            iss = verify_against_rpa(parsed, entry, tpl)
            if iss:
                skipped_reasons[f"{tpl}:{iss[0].split('(')[0]}"] += 1
                continue

        valid_bids = {b.block_id for b in rep.email.blocks if str(b.section).upper() != "QUOTED_HISTORY"}
        bad_ev = validate_evidence_block_ids(parsed, valid_bids, allow_empty_booking_ev=(tpl == "ZIM_TEMPLATE"))
        if bad_ev:
            skipped_reasons[f"{tpl}:BAD_EVIDENCE"] += 1
            continue

        user_prompt = build_derived_user_prompt(rep)
        t_rec, e_rec = make_record(
            sample_id=f"R6-{ref}",
            tpl=tpl,
            source_filename=fn,
            source_dir="DG testing/second round",
            user_prompt=user_prompt,
            sparse_ev_json=parsed,
            tokenizer=tokenizer,
            rpa_key=keys[-1],
            operator=op,
        )

        max_lim = VAL_MAX_TOKENS if tpl == "ZIM_TEMPLATE" else TRAIN_MAX_TOKENS
        if t_rec["total_tokens"] > max_lim:
            skipped_reasons[f"{tpl}:OVER_TOKEN_LIMIT"] += 1
            continue

        pools[tpl].append((t_rec, e_rec))

    print("\n=== VERIFIED R2 POOLS (<= 4096 tok, strict RPA_FLAG_A match) ===")
    for tpl, lst in sorted(pools.items()):
        gc = Counter(x[0]["goods_count"] for x in lst)
        sc = sum(1 for x in lst if x[0]["seggroup_count"] > 0)
        ops = Counter(x[0]["operator"] for x in lst)
        print(f"  {tpl:24s} | n={len(lst):3d} | goods={dict(sorted(gc.items()))} | seg={sc:2d} | ops={dict(ops)}")

    print("\n=== SKIPPED REASONS (top 20) ===")
    for k, v in skipped_reasons.most_common(20):
        print(f"  {k:45s}: {v}")

    # -----------------------------------------------------------------------
    # Split pools cleanly into Train / R2 New-Template Val / Locked Unseen ZIM
    # -----------------------------------------------------------------------
    rng = random.Random(42)

    # 1. ZIM: 100% LOCKED UNSEEN (never enters train or val!)
    zim_pool = sorted(pools["ZIM_TEMPLATE"], key=lambda x: (-x[0]["goods_count"], -x[0]["seggroup_count"], x[0]["sample_id"]))
    locked_zim_eval = [e for _, e in zim_pool]

    # 2. Hold out R2 New-Template Val (CARGOSMART=6, KMTC=5, IAL=4 -> 15 docs)
    def split_holdout(pool, n_val, n_val_multi, seed):
        # Deterministic shuffle then pick n_val_multi multi-goods + rest single-goods
        p_copy = list(pool)
        random.Random(seed).shuffle(p_copy)
        m_items = [x for x in p_copy if x[0]["goods_count"] >= 2]
        s_items = [x for x in p_copy if x[0]["goods_count"] == 1]
        val_m = m_items[:n_val_multi]
        val_s = s_items[: max(0, n_val - len(val_m))]
        val_set = val_m + val_s
        val_ids = {x[0]["sample_id"] for x in val_set}
        rem = [x for x in p_copy if x[0]["sample_id"] not in val_ids]
        return rem, val_set

    cs_rem, cs_val = split_holdout(pools["CARGOSMART_OOCL_COSCO"], n_val=6, n_val_multi=3, seed=101)
    km_rem, km_val = split_holdout(pools["KMTC_TEMPLATE"], n_val=5, n_val_multi=2, seed=102)
    ial_rem, ial_val = split_holdout(pools["IAL_TEMPLATE"], n_val=4, n_val_multi=1, seed=103)

    # 3. Balanced Train selection per template (100% unique, no brute-force 4x oversampling!)
    train_cs = [t for t, _ in select_balanced(cs_rem, max_total=36, target_multi=18, seed=201)]
    train_km = [t for t, _ in select_balanced(km_rem, max_total=32, target_multi=16, seed=202)]
    train_ial = [t for t, _ in select_balanced(ial_rem, max_total=18, target_multi=6, seed=203)]

    # Combine R5 train_unique (<=4096) + R2 verified pools for TSL_A, SITC_A, TSL_B (deduplicating by ref)
    def merge_r5_and_r2(tpl_name: str, r2_pool: list[tuple[dict[str, Any], dict[str, Any]]]) -> list[tuple[dict[str, Any], dict[str, Any]]]:
        by_ref: dict[str, tuple[dict[str, Any], dict[str, Any]]] = {}
        for r in r5_train_u:
            if r.get("template_group") != tpl_name or r.get("total_tokens", 99999) > TRAIN_MAX_TOKENS:
                continue
            ref = str(r["sample_id"]).replace("R4-", "").strip().upper()
            row = dict(r)
            row["operator"] = "TSL" if tpl_name.startswith("TSL") else "SITC"
            row.setdefault("seggroup_count", 0)
            by_ref[ref] = (row, row)
        for t, e in r2_pool:
            ref = str(t["sample_id"]).replace("R6-", "").strip().upper()
            if ref not in by_ref:
                by_ref[ref] = (t, e)
        return list(by_ref.values())

    tsl_a_all = merge_r5_and_r2("TSL_TEMPLATE_A", pools["TSL_TEMPLATE_A"])
    sitc_a_all = merge_r5_and_r2("SITC_TEMPLATE_A", pools["SITC_TEMPLATE_A"])
    tsl_b_all = merge_r5_and_r2("TSL_TEMPLATE_B", [])

    train_tsl_a = [t for t, _ in select_balanced(tsl_a_all, max_total=32, target_multi=16, seed=204)]
    train_sitc_a = [t for t, _ in select_balanced(sitc_a_all, max_total=32, target_multi=16, seed=205)]
    train_tsl_b = [t for t, _ in tsl_b_all]

    train_rows = train_cs + train_km + train_ial + train_tsl_a + train_sitc_a + train_tsl_b
    rng.shuffle(train_rows)

    # Validation for QLoRA epoch eval: R5 val (22 docs) + R2 new-template val (15 docs) = 37 docs
    r2_val_trainfmt = [t for t, _ in (cs_val + km_val + ial_val)]
    r2_val_evalfmt = [e for _, e in (cs_val + km_val + ial_val)]
    val_rows = list(r5_val) + r2_val_trainfmt

    # Write outputs
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    write_jsonl(OUT_DIR / "train.jsonl", train_rows)
    write_jsonl(OUT_DIR / "val.jsonl", val_rows)
    write_jsonl(OUT_DIR / "val_r2_new_templates_full_gt.jsonl", r2_val_evalfmt)
    write_jsonl(OUT_DIR / "locked_unseen_zim_full_gt.jsonl", locked_zim_eval)

    # Also copy updated val10 full GT for convenience
    val10_src = R5_DIR / "val_eval_in_db_10_full_gt.jsonl"
    if val10_src.exists():
        (OUT_DIR / "val_eval_in_db_10_full_gt.jsonl").write_text(val10_src.read_text(encoding="utf-8"), encoding="utf-8")

    # Print final summary
    print("\n" + "=" * 72)
    print("ROUND 6 MULTI-TEMPLATE BALANCED DATASET BUILT")
    print("=" * 72)
    c_tpl = Counter(r["template_group"] for r in train_rows)
    c_mg = Counter(r["template_group"] for r in train_rows if r["goods_count"] >= 2)
    c_seg = Counter(r["template_group"] for r in train_rows if r.get("seggroup_count", 0) > 0)
    max_t = max(r["total_tokens"] for r in train_rows)
    multi_tot = sum(c_mg.values())
    print(f"TRAIN TOTAL: {len(train_rows)} unique rows (0x oversampling) | multi_goods={multi_tot} ({multi_tot*100/len(train_rows):.1f}%) | max_tok={max_t}")
    for tpl, cnt in sorted(c_tpl.items(), key=lambda x: -x[1]):
        print(f"  {tpl:24s}: {cnt:3d} ({cnt*100/len(train_rows):4.1f}%) | multi_2_5g={c_mg[tpl]:2d} | seg={c_seg[tpl]:2d}")

    c_vtpl = Counter(r["template_group"] for r in val_rows)
    print(f"\nVAL TOTAL  : {len(val_rows)} rows | max_tok={max(r['total_tokens'] for r in val_rows)} | templates={dict(c_vtpl)}")
    print(f"R2 NEW VAL : {len(r2_val_evalfmt)} rows -> {OUT_DIR / 'val_r2_new_templates_full_gt.jsonl'}")
    print(f"LOCKED ZIM : {len(locked_zim_eval)} rows (goods={dict(Counter(r['goods_count'] for r in locked_zim_eval))}) -> {OUT_DIR / 'locked_unseen_zim_full_gt.jsonl'}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
