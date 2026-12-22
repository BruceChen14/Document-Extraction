"""
Generate synthetic V2 multi-format test fixtures (.pdf, .docx, .eml) for OOG_V1 and DG_BOOKING_V1.
Run from repo root:
    python parser/tests/generate_v2_fixtures.py
"""
from __future__ import annotations

from email.message import EmailMessage
from pathlib import Path

import fitz  # PyMuPDF
from docx import Document as DocxDocument

REPO_ROOT = Path(__file__).resolve().parents[2]
FIXTURES_ROOT = REPO_ROOT / "tests" / "fixtures"


def _create_pdf_with_table(
    output_path: Path,
    title: str,
    header_lines: list[str],
    table_headers: list[str],
    table_rows: list[list[str]],
) -> None:
    output_path.parent.mkdir(parents=True, exist_ok=True)
    doc = fitz.open()
    page = doc.new_page(width=595, height=842)

    y = 50
    page.insert_text((45, y), title, fontsize=14, fontname="helv")
    y += 28
    for line in header_lines:
        page.insert_text((45, y), line, fontsize=10, fontname="helv")
        y += 18

    y += 16
    col_count = len(table_headers)
    table_x0 = 45
    table_w = 505
    col_w = table_w / col_count
    row_h = 24
    all_rows = [table_headers] + table_rows

    for r_idx, row in enumerate(all_rows):
        y0 = y + r_idx * row_h
        y1 = y0 + row_h
        for c_idx, cell_text in enumerate(row):
            x0 = table_x0 + c_idx * col_w
            x1 = x0 + col_w
            rect = fitz.Rect(x0, y0, x1, y1)
            page.draw_rect(rect, color=(0.2, 0.2, 0.2), width=0.6)
            page.insert_text((x0 + 4, y0 + 15), cell_text, fontsize=8.5, fontname="helv")

    doc.save(str(output_path))
    doc.close()


def _create_docx_with_table(
    output_path: Path,
    title: str,
    header_lines: list[str],
    table_headers: list[str],
    table_rows: list[list[str]],
) -> None:
    output_path.parent.mkdir(parents=True, exist_ok=True)
    doc = DocxDocument()
    doc.add_paragraph(title)
    for line in header_lines:
        doc.add_paragraph(line)

    tbl = doc.add_table(rows=1 + len(table_rows), cols=len(table_headers))
    for c_idx, h in enumerate(table_headers):
        tbl.cell(0, c_idx).text = h
    for r_idx, row in enumerate(table_rows, start=1):
        for c_idx, val in enumerate(row):
            tbl.cell(r_idx, c_idx).text = val

    doc.save(str(output_path))


def _create_html_eml(
    output_path: Path,
    subject: str,
    sender: str,
    recipient: str,
    message_id: str,
    header_lines: list[str],
    table_headers: list[str],
    table_rows: list[list[str]],
) -> None:
    output_path.parent.mkdir(parents=True, exist_ok=True)
    msg = EmailMessage()
    msg["From"] = sender
    msg["To"] = recipient
    msg["Subject"] = subject
    msg["Message-ID"] = message_id

    plain_lines = header_lines + ["", " | ".join(table_headers)] + [" | ".join(r) for r in table_rows]
    msg.set_content("\n".join(plain_lines))

    th_html = "".join(f"<th>{h}</th>" for h in table_headers)
    tr_html = "".join(
        "<tr>" + "".join(f"<td>{c}</td>" for c in row) + "</tr>"
        for row in table_rows
    )
    p_html = "".join(f"<p>{line}</p>" for line in header_lines)
    html_body = f"<html><body>{p_html}<table border='1'><tr>{th_html}</tr>{tr_html}</table></body></html>"
    msg.add_alternative(html_body, subtype="html")
    output_path.write_bytes(msg.as_bytes())


def generate_all() -> None:
    # 1. OOG_V1 fixtures (.pdf, .docx, .eml)
    oog_dir = FIXTURES_ROOT / "oog"
    oog_headers = [
        "BOOKING NO: OOG-2026-7701",
        "SHIPPER: TAIWAN HEAVY MACHINERY CO., LTD.",
        "PORT OF LOADING: KAOHSIUNG",
        "PORT OF DISCHARGE: LOS ANGELES",
        "COMMODITY: INDUSTRIAL TURBINE GENERATOR",
    ]
    oog_cols = ["EQUIPMENT", "LENGTH", "WIDTH", "HEIGHT", "WEIGHT", "OVER HEIGHT"]
    oog_rows = [
        ["40FR", "1150 cm", "310 cm", "295 cm", "24500 KGS", "65 cm"],
    ]

    _create_pdf_with_table(oog_dir / "oog_request_sample.pdf", "OUT OF GAUGE (OOG) CARGO REQUEST", oog_headers, oog_cols, oog_rows)
    _create_docx_with_table(oog_dir / "oog_request_sample.docx", "OUT OF GAUGE (OOG) CARGO REQUEST", oog_headers, oog_cols, oog_rows)
    _create_html_eml(
        oog_dir / "oog_request_sample.eml",
        subject="OOG Flat Rack Request - OOG-2026-7701",
        sender="logistics@taiwanheavy.com",
        recipient="oog.desk@carrier.com",
        message_id="<oog-2026-7701@taiwanheavy.com>",
        header_lines=["OUT OF GAUGE (OOG) CARGO REQUEST"] + oog_headers,
        table_headers=oog_cols,
        table_rows=oog_rows,
    )

    # 2. DG_BOOKING_V1 fixtures (.pdf, .docx, .eml)
    dg_dir = FIXTURES_ROOT / "dg_booking"
    dg_headers = [
        "BOOKING NO: DG-2026-8801",
        "SHIPPER: FORMOSA SPECIALTY CHEMICALS CORP.",
        "24H EMERGENCY CONTACT: CHEMTREC +1-703-527-3887",
        "PORT OF LOADING: KAOHSIUNG",
        "PORT OF DISCHARGE: LOS ANGELES",
    ]
    dg_cols = ["UN NO", "CLASS", "PROPER SHIPPING NAME", "PG", "FLASH PT", "GROSS WT", "NET WT"]
    dg_rows = [
        ["UN 1993", "3", "FLAMMABLE LIQUID, N.O.S.", "II", "23 C", "520 KGS", "450 KGS"],
        ["UN 1789", "8", "HYDROCHLORIC ACID", "II", "", "800 KGS", "700 KGS"],
    ]

    _create_pdf_with_table(dg_dir / "dg_booking_sample.pdf", "DANGEROUS GOODS (DG) BOOKING REQUEST", dg_headers, dg_cols, dg_rows)
    _create_docx_with_table(dg_dir / "dg_booking_sample.docx", "DANGEROUS GOODS (DG) BOOKING REQUEST", dg_headers, dg_cols, dg_rows)
    _create_html_eml(
        dg_dir / "dg_booking_sample.eml",
        subject="DG Booking Request UN 1993 / UN 1789 - DG-2026-8801",
        sender="hazmat@formosachem.com",
        recipient="dg.desk@carrier.com",
        message_id="<dg-2026-8801@formosachem.com>",
        header_lines=["DANGEROUS GOODS (DG) BOOKING REQUEST"] + dg_headers,
        table_headers=dg_cols,
        table_rows=dg_rows,
    )

    print("Generated OOG_V1 and DG_BOOKING_V1 fixtures (.pdf, .docx, .eml) successfully.")


if __name__ == "__main__":
    generate_all()
