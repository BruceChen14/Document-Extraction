"""
Deterministic, verbatim-evidence-grounded template extractor for the 3 carrier DG formats:
- TSL_TEMPLATE_A
- SITC_TEMPLATE_A
- TSL_TEMPLATE_B

Every extracted field is strictly anchored to an actual `E_BODY_Bxxx` block from the
C#-parsed DocumentRepresentation JSON so it passes DeterministicValidator with 0 blocking errors.
"""
from __future__ import annotations

import json
import re
from typing import Any, Optional

EMPTY_SET = {"", "NONE", "NIL", "N/A", "NA", "-", "--", "/", "NULL"}
EMPTY_PKG_SET = EMPTY_SET | {"NO"}
VOYAGE_ONLY_RE = re.compile(r"^(?:V[- ]?)?\d{2,4}[A-Za-z]{0,2}$", re.I)

HEADER_KEYS = ["operator", "bookingRef", "reqNo", "addInfo", "otherDetails"]
VOYAGE_KEYS = ["vessel", "voyage", "commonVoyage", "pol", "dport", "pod", "feeder"]
CONTAINER_KEYS = ["containerCount", "containerSize", "containerType"]
GOODS_KEYS = [
    "unNo", "imdgClass", "psn", "techName", "packingGroup",
    "flashPoint", "flashPointUnit",
    "grossWeight", "grossWeightUnit", "netWeight", "netWeightUnit",
    "capacity", "capacityUnit",
    "innerPkgQty", "innerPkgType", "innerPkgDesc",
    "outerPkgQty", "outerPkgType", "outerPkgDesc",
    "nec", "necUnit", "commodityName",
    "marinePollutant", "limitedQty", "exceptedQty",
    "controlTemp", "emergencyTemp", "goodsAddInfo",
]
SEGGROUP_KEYS = ["goodsSeq", "segGroupCode"]


def nf() -> dict[str, Any]:
    return {"rawValue": None, "status": "NOT_FOUND", "evidence": []}


def pf(val: Optional[str], block_id: str, quote: str) -> dict[str, Any]:
    if val is None:
        return nf()
    s = str(val).strip()
    if not s or s.upper() in EMPTY_SET:
        return nf()
    return {
        "rawValue": s,
        "status": "PRESENT",
        "evidence": [{"blockId": block_id, "quote": quote}],
    }


def clean_val(v: Optional[str]) -> Optional[str]:
    if v is None:
        return None
    s = re.sub(r"\s+", " ", v).strip()
    if not s or s.upper() in EMPTY_SET:
        return None
    return s


def get_latest_blocks(repr_obj: dict[str, Any]) -> list[dict[str, Any]]:
    email = repr_obj.get("email") or {}
    blocks = email.get("blocks") or []
    latest = [b for b in blocks if b.get("section") == "LATEST_BODY" and b.get("type") != "table_cell"]
    return latest if latest else [b for b in blocks if b.get("type") != "table_cell"]


def make_empty_goods() -> dict[str, Any]:
    return {k: nf() for k in GOODS_KEYS}


def make_empty_voyage() -> dict[str, Any]:
    return {k: nf() for k in VOYAGE_KEYS}


def make_empty_container() -> dict[str, Any]:
    return {k: nf() for k in CONTAINER_KEYS}


def parse_pkg_qty_type(text: str) -> tuple[Optional[str], Optional[str]]:
    s = clean_val(text)
    if not s or s.upper() in EMPTY_PKG_SET:
        return None, None
    # e.g. "40 x 1A1 Steel drums, non-removable head" or "203 x Unpackaged"
    m = re.match(r"^(\d+)\s*[xX×*]\s*(.+)$", s)
    if m:
        return m.group(1).strip(), clean_val(m.group(2))
    # e.g. "1/ MEGC"
    m = re.match(r"^(\d+)\s*/\s*(.+)$", s)
    if m:
        return m.group(1).strip(), clean_val(m.group(2))
    # e.g. "302 CTNS", "800DRUMS", "15PKGS", "1 ISO TANK"
    m = re.match(r"^(\d+)\s*([A-Za-z].*)$", s)
    if m:
        return m.group(1).strip(), clean_val(m.group(2))
    return None, s


def parse_tsl_a(blocks: list[dict[str, Any]]) -> dict[str, Any]:
    res: dict[str, Any] = {
        "schema": "DG_REQUEST_V1",
        "schemaVersion": "1.0",
        **{k: nf() for k in HEADER_KEYS},
    }
    voy1 = make_empty_voyage()
    voy2 = make_empty_voyage()
    has_voy2 = False
    containers: list[dict[str, Any]] = []
    goods_list: list[dict[str, Any]] = []
    seg_list: list[dict[str, Any]] = []

    pol_b = None
    transfer_b = None
    pod_b = None
    final_dest_b = None
    cur_goods: Optional[dict[str, Any]] = None

    def flush_goods():
        nonlocal cur_goods
        if cur_goods and (cur_goods["unNo"]["status"] == "PRESENT" or cur_goods["psn"]["status"] == "PRESENT"):
            goods_list.append(cur_goods)
        cur_goods = None

    for b in blocks:
        bid = b["block_id"]
        txt = (b.get("text") or "").strip()
        if not txt:
            continue

        # 01: Booking No
        m = re.match(r"^01:\s*Booking No\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                res["bookingRef"] = pf(v, bid, txt)
            continue

        # 02: 1st Vessel Name
        m = re.match(r"^02:\s*1st Vessel Name\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                voy1["vessel"] = pf(v, bid, txt)
            continue

        # 03: 1st Voyage No
        m = re.match(r"^03:\s*1st Voyage No\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                voy1["voyage"] = pf(v, bid, txt)
            continue

        # 04: POL
        m = re.match(r"^04:\s*POL\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                pol_b = (v, bid, txt)
            continue

        # 06: 2nd Vessel Name
        m = re.match(r"^06:\s*2nd Vessel Name\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                voy2["vessel"] = pf(v, bid, txt)
                has_voy2 = True
            continue

        # 07: 2nd Voyage No
        m = re.match(r"^07:\s*2nd Voyage No\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                voy2["voyage"] = pf(v, bid, txt)
                has_voy2 = True
            continue

        # 08: Port of Transfer
        m = re.match(r"^08:\s*Port of Transfer\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                transfer_b = (v, bid, txt)
            continue

        # 09: POD
        m = re.match(r"^09:\s*POD\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                pod_b = (v, bid, txt)
            continue

        # 11: Final Destination
        m = re.match(r"^11:\s*Final Destination\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                final_dest_b = (v, bid, txt)
            continue

        # 13: EMERGENCY TEL NO (+ optional Request Number on same line)
        m = re.match(r"^13:\s*EMERGENCY TEL NO\s*:\s*(.*)$", txt, re.I)
        if m:
            rest = m.group(1).strip()
            rm = re.search(r"Request Number\s*:\s*([^\s]+)", rest, re.I)
            if rm:
                res["reqNo"] = pf(rm.group(1).strip(), bid, txt)
                contact = rest[:rm.start()].strip()
            else:
                contact = rest
            c = clean_val(contact)
            if c:
                res["addInfo"] = pf(c, bid, txt)
            continue

        # Separate Request Number line
        m = re.match(r"^Request Number\s*:\s*([^\s]+)", txt, re.I)
        if m and res["reqNo"]["status"] != "PRESENT":
            res["reqNo"] = pf(m.group(1).strip(), bid, txt)
            continue

        # 14: Container_Type: 20GP Ctnr Num: 1
        m = re.match(r"^14:\s*Container[_\s]*Type\s*:\s*([A-Za-z0-9'\"]+)\s+Ctnr\s*Num\s*:\s*(\d+)", txt, re.I)
        if m:
            ctype_raw = m.group(1).strip()
            cnt = m.group(2).strip()
            c_row = make_empty_container()
            c_row["containerCount"] = pf(cnt, bid, txt)
            sm = re.match(r"^(20|40|45)\s*['’]?\s*([A-Za-z]{2,4})$", ctype_raw)
            if sm:
                c_row["containerSize"] = pf(sm.group(1), bid, txt)
                c_row["containerType"] = pf(sm.group(2).upper(), bid, txt)
            else:
                c_row["containerType"] = pf(ctype_raw, bid, txt)
            containers.append(c_row)
            continue

        # 15: UN No (starts a new goods item)
        m = re.match(r"^15:\s*UN No\s*:\s*(.*)$", txt, re.I)
        if m:
            flush_goods()
            cur_goods = make_empty_goods()
            v = clean_val(m.group(1))
            if v:
                cur_goods["unNo"] = pf(v, bid, txt)
            continue

        if cur_goods is None:
            continue

        # 16: IMCO Class / (Subsidiary Risk) : 8/ or 3/6.1
        m = re.match(r"^16:\s*IMCO Class.*?:\s*(.*)$", txt, re.I)
        if m:
            raw = m.group(1).strip()
            parts = [p.strip() for p in raw.split("/")]
            cls = clean_val(parts[0]) if parts else None
            if cls:
                cur_goods["imdgClass"] = pf(cls, bid, txt)
            continue

        # 17: Proper Shipping Name
        m = re.match(r"^17:\s*Proper Shipping Name\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                cur_goods["psn"] = pf(v, bid, txt)
            continue

        # 18: Technical Name
        m = re.match(r"^18:\s*Technical Name.*?:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                cur_goods["techName"] = pf(v, bid, txt)
            continue

        # 19: Limited Quantity/Excepted Quantity : 0/ or Y/N
        m = re.match(r"^19:\s*Limited Quantity/Excepted Quantity\s*:\s*(.*)$", txt, re.I)
        if m:
            parts = [p.strip() for p in m.group(1).split("/")]
            if len(parts) >= 1 and parts[0].upper() in {"Y", "N", "YES", "NO"}:
                cur_goods["limitedQty"] = pf(parts[0].upper(), bid, txt)
            if len(parts) >= 2 and parts[1].upper() in {"Y", "N", "YES", "NO"}:
                cur_goods["exceptedQty"] = pf(parts[1].upper(), bid, txt)
            continue

        # 20: Gross / Net Weight in Unit KGS : 3420/3150
        m = re.match(r"^20:\s*Gross\s*/\s*Net Weight in Unit\s+([A-Za-z]+)\s*:\s*(.*)$", txt, re.I)
        if m:
            unit = m.group(1).strip()
            parts = [p.strip() for p in m.group(2).split("/")]
            if len(parts) >= 1 and clean_val(parts[0]):
                gw = re.sub(r"[^0-9.,]", "", parts[0])
                if gw:
                    cur_goods["grossWeight"] = pf(gw, bid, txt)
                    cur_goods["grossWeightUnit"] = pf(unit, bid, txt)
            if len(parts) >= 2 and clean_val(parts[1]):
                nw = re.sub(r"[^0-9.,]", "", parts[1])
                if nw:
                    cur_goods["netWeight"] = pf(nw, bid, txt)
                    cur_goods["netWeightUnit"] = pf(unit, bid, txt)
            continue

        # 21: Number and Type of Outer Packing : 15PKGS
        m = re.match(r"^21:\s*Number and Type of Outer Packing\s*:\s*(.*)$", txt, re.I)
        if m:
            raw = clean_val(m.group(1))
            if raw:
                qty, ptype = parse_pkg_qty_type(raw)
                if qty:
                    cur_goods["outerPkgQty"] = pf(qty, bid, txt)
                if ptype:
                    cur_goods["outerPkgType"] = pf(ptype, bid, txt)
                cur_goods["outerPkgDesc"] = pf(raw, bid, txt)
            continue

        # 22: Number and Type of Inner Packing
        m = re.match(r"^22:\s*Number and Type of Inner Packing\s*:\s*(.*)$", txt, re.I)
        if m:
            raw = clean_val(m.group(1))
            if raw and not raw.startswith("0 "):
                qty, ptype = parse_pkg_qty_type(raw)
                if qty and qty != "0":
                    cur_goods["innerPkgQty"] = pf(qty, bid, txt)
                    if ptype:
                        cur_goods["innerPkgType"] = pf(ptype, bid, txt)
                    cur_goods["innerPkgDesc"] = pf(raw, bid, txt)
            continue

        # 23: Flashpoint (Minimum in Celsius) : 253C or 30
        m = re.match(r"^23:\s*Flashpoint.*?:\s*(.*)$", txt, re.I)
        if m:
            raw = clean_val(m.group(1))
            if raw:
                fm = re.match(r"^([+-]?\d+(?:\.\d+)?)\s*(°?C|℃|F|°F)?$", raw, re.I)
                if fm:
                    cur_goods["flashPoint"] = pf(fm.group(1), bid, txt)
                    if fm.group(2):
                        cur_goods["flashPointUnit"] = pf(fm.group(2), bid, txt)
                    else:
                        cur_goods["flashPointUnit"] = pf("C", bid, txt)
            continue

        # 24: Packing Group / Packing Code : II/1A1 or /4G
        m = re.match(r"^24:\s*Packing Group\s*/\s*Packing Code\s*:\s*(.*)$", txt, re.I)
        if m:
            parts = [p.strip() for p in m.group(1).split("/")]
            pg = parts[0].upper() if parts else ""
            if pg in {"I", "II", "III"}:
                cur_goods["packingGroup"] = pf(pg, bid, txt)
            continue

        # 25: Marine Pollutant (Yes/No/Severe) : N
        m = re.match(r"^25:\s*Marine Pollutant.*?:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                cur_goods["marinePollutant"] = pf(v, bid, txt)
            continue

        # 26: EMS : F-A, S-B
        m = re.match(r"^26:\s*EMS\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                cur_goods["goodsAddInfo"] = pf(v, bid, txt)
            continue

    flush_goods()

    # Wire voyage ports
    voyages: list[dict[str, Any]] = []
    if voy1["vessel"]["status"] == "PRESENT":
        if pol_b:
            voy1["pol"] = pf(*pol_b)
        if has_voy2 and transfer_b:
            voy1["dport"] = pf(*transfer_b)
            voy1["pod"] = pf(*pod_b) if pod_b else pf(*transfer_b)
        else:
            if pod_b:
                voy1["dport"] = pf(*pod_b)
                voy1["pod"] = pf(*pod_b)
            elif final_dest_b:
                voy1["dport"] = pf(*final_dest_b)
                voy1["pod"] = pf(*final_dest_b)
        voyages.append(voy1)
    if has_voy2 and voy2["vessel"]["status"] == "PRESENT":
        if transfer_b:
            voy2["pol"] = pf(*transfer_b)
        elif pol_b:
            voy2["pol"] = pf(*pol_b)
        if pod_b:
            voy2["dport"] = pf(*pod_b)
            voy2["pod"] = pf(*pod_b)
        elif final_dest_b:
            voy2["dport"] = pf(*final_dest_b)
            voy2["pod"] = pf(*final_dest_b)
        voyages.append(voy2)

    res["voyages"] = {
        "status": "PRESENT" if voyages else "NOT_FOUND",
        "items": voyages,
        "evidence": voyages[0]["vessel"]["evidence"] if voyages else [],
    }
    res["containers"] = {
        "status": "PRESENT" if containers else "NOT_FOUND",
        "items": containers,
        "evidence": containers[0]["containerType"]["evidence"] if containers else [],
    }
    res["goods"] = {
        "status": "PRESENT" if goods_list else "NOT_FOUND",
        "items": goods_list,
        "evidence": goods_list[0]["unNo"]["evidence"] if goods_list else [],
    }
    res["segGroups"] = {
        "status": "PRESENT" if seg_list else "NOT_FOUND",
        "items": seg_list,
        "evidence": [],
    }
    return res


def parse_sitc_a(blocks: list[dict[str, Any]]) -> dict[str, Any]:
    res: dict[str, Any] = {
        "schema": "DG_REQUEST_V1",
        "schemaVersion": "1.0",
        **{k: nf() for k in HEADER_KEYS},
    }
    voy = make_empty_voyage()
    containers: list[dict[str, Any]] = []
    g = make_empty_goods()

    # Merge "label on line N, value on line N+1" only when line N ends with ":" and has empty value
    n = len(blocks)
    i = 0
    raw_vessel = None
    raw_voyage = None
    ems_val = None
    pkg_code_val = None

    def get_val(idx: int, after_colon: str, allow_colon_next: bool = False) -> tuple[Optional[str], str, str]:
        bid = blocks[idx]["block_id"]
        txt = (blocks[idx].get("text") or "").strip()
        v = clean_val(after_colon)
        # Handle "Contact number with country Code: Mobile:" where actual number is on next block
        if v and v.rstrip(":：").upper() in {"MOBILE", "TEL", "PHONE"}:
            v = None
        if v:
            return v, bid, txt
        if idx + 1 < n:
            nxt = (blocks[idx + 1].get("text") or "").strip()
            # Never steal the next numbered template line (e.g. "18. Number/kind...")
            if nxt and not re.match(r"^\d+\.", nxt):
                if allow_colon_next or (":" not in nxt[:35] and "：" not in nxt[:35]):
                    nv = clean_val(nxt)
                    if nv:
                        return nv, blocks[idx + 1]["block_id"], nxt
        return None, bid, txt

    while i < n:
        bid = blocks[i]["block_id"]
        txt = (blocks[i].get("text") or "").strip()
        i += 1
        if not txt:
            continue

        # Strip optional leading "1. " or "10."
        t = re.sub(r"^\d+\.\s*", "", txt).strip()

        m = re.match(r"^Booking ref no\.?\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                res["bookingRef"] = pf(v, eb, eq)
            continue

        m = re.match(r"^Shipper ref no\.?\s*\(?S/O\)?\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                res["reqNo"] = pf(v, eb, eq)
            continue

        m = re.match(r"^Vessel\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                raw_vessel = (v, eb, eq)
            continue

        m = re.match(r"^Voyage\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                raw_voyage = (v, eb, eq)
            continue

        m = re.match(r"^POL\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                voy["pol"] = pf(v, eb, eq)
            continue

        m = re.match(r"^POD\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                voy["dport"] = pf(v, eb, eq)
                if voy["pod"]["status"] != "PRESENT":
                    voy["pod"] = pf(v, eb, eq)
            continue

        m = re.match(r"^Final Destination\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                voy["pod"] = pf(v, eb, eq)
            continue

        m = re.match(r"^Container\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                c_row = make_empty_container()
                # e.g. "2*20 TANK", "1*20' ISO TANK", "1*20’GP", "2 X 40’GP", "1X20' ISO TANK (**EMPTY UNCLEAN**)"
                cm = re.search(r"(\d+)\s*[xX*×]\s*(20|40|45)\s*['’]?\s*(GP|HQ|HC|TK|RF|RH|OT|FR|ISO\s*TANK|TANK)", v, re.I)
                if cm:
                    c_row["containerCount"] = pf(cm.group(1), eb, eq)
                    c_row["containerSize"] = pf(cm.group(2), eb, eq)
                    ct = cm.group(3).upper().strip()
                    if "TANK" in ct:
                        ct = "TANK" if "TANK" in eq.upper() else ct
                    c_row["containerType"] = pf(ct, eb, eq)
                else:
                    cm2 = re.search(r"(20|40|45)\s*['’]?\s*(GP|HQ|HC|TK|RF|TANK)", v, re.I)
                    if cm2:
                        c_row["containerCount"] = pf("1", eb, eq) if "1" in eq else nf()
                        c_row["containerSize"] = pf(cm2.group(1), eb, eq)
                        c_row["containerType"] = pf(cm2.group(2).upper(), eb, eq)
                if c_row["containerType"]["status"] == "PRESENT":
                    containers.append(c_row)
            continue

        m = re.match(r"^Class\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                cm = re.match(r"^(\d(?:\.\d)?)", v)
                g["imdgClass"] = pf(cm.group(1) if cm else v, eb, eq)
            continue

        m = re.match(r"^UN\s*NO\.?\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                um = re.search(r"\b(\d{4})\b", v)
                g["unNo"] = pf(um.group(1) if um else v, eb, eq)
            continue

        m = re.match(r"^PSN(?:\s*\([^)]*\))?\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                g["psn"] = pf(v, eb, eq)
            continue

        m = re.match(r"^(?:Chemical|Technical)\s*Name\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                g["techName"] = pf(v, eb, eq)
            continue

        m = re.match(r"^Packing\s*group\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                pm = re.match(r"^(III|II|I)\b", v.upper())
                if pm:
                    g["packingGroup"] = pf(pm.group(1), eb, eq)
            continue

        m = re.match(r"^Flash\s*point.*?[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                fm = re.search(r"([+-]?\d+(?:\.\d+)?)\s*(°C|℃|C|F|°F)?", v, re.I)
                if fm:
                    g["flashPoint"] = pf(fm.group(1), eb, eq)
                    if fm.group(2):
                        g["flashPointUnit"] = pf(fm.group(2), eb, eq)
            continue

        m = re.match(r"^EMS\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                ems_val = (v, eb, eq)
            continue

        m = re.match(r"^Number/kind/type of inner pkgs\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v and v.upper() not in EMPTY_PKG_SET:
                qty, ptype = parse_pkg_qty_type(v)
                if qty:
                    g["innerPkgQty"] = pf(qty, eb, eq)
                if ptype:
                    g["innerPkgType"] = pf(ptype, eb, eq)
                g["innerPkgDesc"] = pf(v, eb, eq)
            continue

        m = re.match(r"^Number/kind/type of outer pkgs\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v and v.upper() not in EMPTY_PKG_SET:
                qty, ptype = parse_pkg_qty_type(v)
                if qty:
                    g["outerPkgQty"] = pf(qty, eb, eq)
                if ptype:
                    g["outerPkgType"] = pf(ptype, eb, eq)
                g["outerPkgDesc"] = pf(v, eb, eq)
            continue

        m = re.match(r"^Total\s*Net\s*weight.*?[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                wm = re.search(r"(\d[\d,]*(?:\.\d+)?)\s*(KGS|KG|MT|LBS|TONS)?", v, re.I)
                if wm:
                    g["netWeight"] = pf(wm.group(1), eb, eq)
                    unit = wm.group(2) if wm.group(2) else ("kg" if "kg" in eq.lower() else None)
                    if unit:
                        g["netWeightUnit"] = pf(unit, eb, eq)
            continue

        m = re.match(r"^Total\s*Gross\s*Weight.*?[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                wm = re.search(r"(\d[\d,]*(?:\.\d+)?)\s*(KGS|KG|MT|LBS|TONS)?", v, re.I)
                if wm:
                    g["grossWeight"] = pf(wm.group(1), eb, eq)
                    unit = wm.group(2) if wm.group(2) else ("kg" if "kg" in eq.lower() else None)
                    if unit:
                        g["grossWeightUnit"] = pf(unit, eb, eq)
            continue

        m = re.match(r"^Total\s*Capacity.*?[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                cm = re.search(r"(\d[\d,]*(?:\.\d+)?)\s*(CBM|M3|L|LITERS|ML)?", v, re.I)
                if cm:
                    g["capacity"] = pf(cm.group(1), eb, eq)
                    if cm.group(2):
                        g["capacityUnit"] = pf(cm.group(2), eb, eq)
            continue

        m = re.match(r"^Marine\s*Pollutant\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                g["marinePollutant"] = pf(v, eb, eq)
            continue

        m = re.match(r"^Contact\s*number.*?[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1), allow_colon_next=True)
            if v:
                res["addInfo"] = pf(v, eb, eq)
            continue

        m = re.match(r"^PACKING\s*CODE\s*[:：]\s*(.*)$", t, re.I)
        if m:
            v, eb, eq = get_val(i - 1, m.group(1))
            if v:
                pkg_code_val = (v, eb, eq)
            continue

    # Fix SITC swapped Vessel / Voyage labels deterministically!
    if raw_vessel and raw_voyage:
        v1, b1, q1 = raw_vessel
        v2, b2, q2 = raw_voyage
        if VOYAGE_ONLY_RE.match(v1) and not VOYAGE_ONLY_RE.match(v2):
            voy["vessel"] = pf(v2, b2, q2)
            voy["voyage"] = pf(v1, b1, q1)
        else:
            voy["vessel"] = pf(v1, b1, q1)
            voy["voyage"] = pf(v2, b2, q2)
    elif raw_vessel:
        voy["vessel"] = pf(*raw_vessel)
    elif raw_voyage:
        voy["voyage"] = pf(*raw_voyage)

    # goodsAddInfo: prefer EMS if present (consistent with TSL), or PACKING CODE if EMS absent
    if ems_val:
        g["goodsAddInfo"] = pf(*ems_val)
    elif pkg_code_val:
        g["goodsAddInfo"] = pf(*pkg_code_val)

    voyages = [voy] if voy["vessel"]["status"] == "PRESENT" else []
    goods_list = [g] if g["unNo"]["status"] == "PRESENT" else []

    res["voyages"] = {
        "status": "PRESENT" if voyages else "NOT_FOUND",
        "items": voyages,
        "evidence": voyages[0]["vessel"]["evidence"] if voyages else [],
    }
    res["containers"] = {
        "status": "PRESENT" if containers else "NOT_FOUND",
        "items": containers,
        "evidence": containers[0]["containerType"]["evidence"] if containers else [],
    }
    res["goods"] = {
        "status": "PRESENT" if goods_list else "NOT_FOUND",
        "items": goods_list,
        "evidence": goods_list[0]["unNo"]["evidence"] if goods_list else [],
    }
    res["segGroups"] = {"status": "NOT_FOUND", "items": [], "evidence": []}
    return res


def parse_tsl_b(blocks: list[dict[str, Any]]) -> dict[str, Any]:
    res: dict[str, Any] = {
        "schema": "DG_REQUEST_V1",
        "schemaVersion": "1.0",
        **{k: nf() for k in HEADER_KEYS},
    }
    voy = make_empty_voyage()
    containers: list[dict[str, Any]] = []
    goods_list: list[dict[str, Any]] = []
    seg_list: list[dict[str, Any]] = []

    cur_cntr_cnt = None
    cur_goods: Optional[dict[str, Any]] = None
    cur_seq_info: Optional[tuple[str, str, str]] = None
    seen_cntr_keys: set[tuple[str, str]] = set()
    cntr_count_by_type: dict[tuple[str, str], list[tuple[str, str, str]]] = {}

    def flush_goods():
        nonlocal cur_goods
        if cur_goods and cur_goods["unNo"]["status"] == "PRESENT":
            goods_list.append(cur_goods)
        cur_goods = None

    for b in blocks:
        bid = b["block_id"]
        txt = (b.get("text") or "").strip()
        if not txt:
            continue

        m = re.match(r"^Booking Number\s*:\s*(.*)$", txt, re.I)
        if m and res["bookingRef"]["status"] != "PRESENT":
            v = clean_val(m.group(1))
            if v:
                res["bookingRef"] = pf(v, bid, txt)
            continue

        m = re.match(r"^POL\s*:\s*([A-Z0-9]{5})\b", txt, re.I)
        if m and voy["pol"]["status"] != "PRESENT":
            voy["pol"] = pf(m.group(1).upper(), bid, txt)
            continue

        m = re.match(r"^POD\s*:\s*([A-Z0-9]{5})\b", txt, re.I)
        if m and voy["pod"]["status"] != "PRESENT":
            voy["dport"] = pf(m.group(1).upper(), bid, txt)
            voy["pod"] = pf(m.group(1).upper(), bid, txt)
            continue

        m = re.match(r"^VESSEL VOYAGE\s*:\s*(.+)$", txt, re.I)
        if m and voy["vessel"]["status"] != "PRESENT":
            raw = m.group(1).strip()
            # e.g. "YM ENLIGHTENMENT 0094S (094S)" or "TAICHUNG 0437S (437S)"
            vm = re.match(r"^(.+?)\s+(\d{3,4}[A-Za-z])\s*(?:\(([^)]+)\))?$", raw)
            if vm:
                voy["vessel"] = pf(vm.group(1).strip(), bid, txt)
                voy["voyage"] = pf(vm.group(2).strip(), bid, txt)
            continue

        m = re.match(r"^1\.\s*Container Seq\.?\s*No\.?\s*:\s*.*?\bof\s+(\d+)\s+CNTR", txt, re.I)
        if m:
            cur_cntr_cnt = (m.group(1).strip(), bid, txt)
            continue

        m = re.match(r"^3\.\s*Container Type/Size\s*:\s*(.*)$", txt, re.I)
        if m:
            raw = m.group(1).strip()
            sm = re.match(r"^(20|40|45)(GP|HQ|HC|TK|RF|RH|OT|FR)", raw, re.I)
            if sm:
                sz, tp = sm.group(1), sm.group(2).upper()
                key = (sz, tp)
                if key not in seen_cntr_keys:
                    seen_cntr_keys.add(key)
                    c_row = make_empty_container()
                    if cur_cntr_cnt:
                        c_row["containerCount"] = pf(*cur_cntr_cnt)
                    c_row["containerSize"] = pf(sz, bid, txt)
                    c_row["containerType"] = pf(tp, bid, txt)
                    containers.append(c_row)
            continue

        m = re.match(r"^4\.\s*Cargo Seq\.?\s*No\.?\s*:\s*(\d+)(?:st|nd|rd|th)?", txt, re.I)
        if m:
            flush_goods()
            cur_goods = make_empty_goods()
            cur_seq_info = (m.group(1).strip(), bid, txt)
            continue

        m = re.match(r"^6\.\s*UN No\.?\s*:\s*(.*)$", txt, re.I)
        if m:
            if cur_goods is None or cur_goods["unNo"]["status"] == "PRESENT":
                flush_goods()
                cur_goods = make_empty_goods()
            v = clean_val(m.group(1))
            if v:
                cur_goods["unNo"] = pf(v, bid, txt)
            continue

        if cur_goods is None:
            continue

        m = re.match(r"^7\.\s*IMO Class\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                cur_goods["imdgClass"] = pf(v, bid, txt)
            continue

        m = re.match(r"^8\.\s*Net Weight\s*:\s*(\d[\d,]*(?:\.\d+)?)\s*([A-Za-z]+)?", txt, re.I)
        if m:
            cur_goods["netWeight"] = pf(m.group(1), bid, txt)
            if m.group(2):
                cur_goods["netWeightUnit"] = pf(m.group(2), bid, txt)
            continue

        m = re.match(r"^9\.\s*Gross Weight\s*:\s*(\d[\d,]*(?:\.\d+)?)\s*([A-Za-z]+)?", txt, re.I)
        if m:
            cur_goods["grossWeight"] = pf(m.group(1), bid, txt)
            if m.group(2):
                cur_goods["grossWeightUnit"] = pf(m.group(2), bid, txt)
            continue

        m = re.match(r"^10\.\s*Proper Shipping Name\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                cur_goods["psn"] = pf(v, bid, txt)
            continue

        m = re.match(r"^11\.\s*Technical Name\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                cur_goods["techName"] = pf(v, bid, txt)
            continue

        m = re.match(r"^12\.\s*Flash Point\s*:\s*([+-]?\d+(?:\.\d+)?)\s*(°C|℃|C|F|°F)?", txt, re.I)
        if m:
            cur_goods["flashPoint"] = pf(m.group(1), bid, txt)
            if m.group(2):
                cur_goods["flashPointUnit"] = pf(m.group(2), bid, txt)
            continue

        m = re.match(r"^13\.\s*Packing Group\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v and v.upper() in {"I", "II", "III"}:
                cur_goods["packingGroup"] = pf(v.upper(), bid, txt)
            continue

        m = re.match(r"^21\.\s*Limited Quantity\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                cur_goods["limitedQty"] = pf(v, bid, txt)
            continue

        m = re.match(r"^22\.\s*Excepted Quantity\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                cur_goods["exceptedQty"] = pf(v, bid, txt)
            continue

        m = re.match(r"^24\.\s*Marine Pollutant\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                cur_goods["marinePollutant"] = pf(v, bid, txt)
            continue

        m = re.match(r"^\d+\.\s*EMS\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                cur_goods["goodsAddInfo"] = pf(v, bid, txt)
            continue

        m = re.match(r"^28\.\s*Emergency Contact\s*:\s*(.*)$", txt, re.I)
        if m and res["addInfo"]["status"] != "PRESENT":
            v = clean_val(m.group(1))
            if v:
                res["addInfo"] = pf(v, bid, txt)
            continue

        m = re.match(r"^29\.\s*Outer Package\s*:\s*(.*)$", txt, re.I)
        if m:
            raw = clean_val(m.group(1))
            if raw:
                qty, ptype = parse_pkg_qty_type(raw)
                if qty:
                    cur_goods["outerPkgQty"] = pf(qty, bid, txt)
                if ptype:
                    cur_goods["outerPkgType"] = pf(ptype, bid, txt)
                cur_goods["outerPkgDesc"] = pf(raw, bid, txt)
            continue

        # Sometimes Outer Package is numbered 31 (e.g. D5C2E210!)
        m = re.match(r"^\d+\.\s*Outer Package\s*:\s*(.*)$", txt, re.I)
        if m and cur_goods["outerPkgDesc"]["status"] != "PRESENT":
            raw = clean_val(m.group(1))
            if raw:
                qty, ptype = parse_pkg_qty_type(raw)
                if qty:
                    cur_goods["outerPkgQty"] = pf(qty, bid, txt)
                if ptype:
                    cur_goods["outerPkgType"] = pf(ptype, bid, txt)
                cur_goods["outerPkgDesc"] = pf(raw, bid, txt)
            continue

        m = re.match(r"^\d+\.\s*Inner Package\s*:\s*(.*)$", txt, re.I)
        if m:
            raw = clean_val(m.group(1))
            if raw:
                qty, ptype = parse_pkg_qty_type(raw)
                if qty:
                    cur_goods["innerPkgQty"] = pf(qty, bid, txt)
                if ptype:
                    cur_goods["innerPkgType"] = pf(ptype, bid, txt)
                cur_goods["innerPkgDesc"] = pf(raw, bid, txt)
            continue

        m = re.match(r"^\d+\.\s*Segregation Group\s*:\s*(.*)$", txt, re.I)
        if m:
            v = clean_val(m.group(1))
            if v:
                s_row = {
                    "goodsSeq": pf(*cur_seq_info) if cur_seq_info else pf(str(len(goods_list) + 1), bid, txt),
                    "segGroupCode": pf(v, bid, txt),
                }
                seg_list.append(s_row)
            continue

        m = re.match(r"^\d+\.\s*Emergency Contact\s*:\s*(.*)$", txt, re.I)
        if m and res["addInfo"]["status"] != "PRESENT":
            v = clean_val(m.group(1))
            if v:
                res["addInfo"] = pf(v, bid, txt)
            continue

    flush_goods()

    # If multiple containers appeared across blocks (e.g. 1st CNTR of 2 CNTR(s)), sum or use max total
    voyages = [voy] if voy["vessel"]["status"] == "PRESENT" else []
    res["voyages"] = {
        "status": "PRESENT" if voyages else "NOT_FOUND",
        "items": voyages,
        "evidence": voyages[0]["vessel"]["evidence"] if voyages else [],
    }
    res["containers"] = {
        "status": "PRESENT" if containers else "NOT_FOUND",
        "items": containers,
        "evidence": containers[0]["containerType"]["evidence"] if containers else [],
    }
    res["goods"] = {
        "status": "PRESENT" if goods_list else "NOT_FOUND",
        "items": goods_list,
        "evidence": goods_list[0]["unNo"]["evidence"] if goods_list else [],
    }
    res["segGroups"] = {
        "status": "PRESENT" if seg_list else "NOT_FOUND",
        "items": seg_list,
        "evidence": seg_list[0]["segGroupCode"]["evidence"] if seg_list else [],
    }
    return res


def extract_from_representation(repr_obj: dict[str, Any], template_group: str) -> dict[str, Any]:
    blocks = get_latest_blocks(repr_obj)
    if template_group == "TSL_TEMPLATE_A":
        return parse_tsl_a(blocks)
    if template_group == "SITC_TEMPLATE_A":
        return parse_sitc_a(blocks)
    if template_group == "TSL_TEMPLATE_B":
        return parse_tsl_b(blocks)
    raise ValueError(f"Unsupported template_group: {template_group}")
