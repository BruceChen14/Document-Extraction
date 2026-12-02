#!/usr/bin/env python3
"""
Deterministic synthetic test fixture generator covering Spec 17.1 Parser test cases.
Generates fixtures under /tests/fixtures using PyMuPDF, OpenCV, and Python email stdlib.
"""

from __future__ import annotations

from email.message import EmailMessage
from pathlib import Path
import cv2
import fitz
import numpy as np


def _make_native_simple_pdf(path: Path) -> None:
    doc = fitz.open()
    page = doc.new_page(width=595, height=842)
    lines = [
        (50, 60, "SHIPPING INSTRUCTION (SI)"),
        (50, 95, "BOOKING NO: YMLU12345678"),
        (50, 120, "SHIPPER: ABC TRADING CO., LTD"),
        (50, 145, "CONSIGNEE: XYZ COMPANY LTD"),
        (50, 170, "PORT OF LOADING: KAOHSIUNG"),
        (50, 195, "PORT OF DISCHARGE: LOS ANGELES"),
        (50, 220, "CONTAINER NO: TGHU1234567 / 40HQ / 18500 KGS"),
    ]
    for x, y, text in lines:
        page.insert_text((x, y), text, fontsize=11, fontname="helv")
    doc.save(str(path))
    doc.close()


def _draw_table(page: fitz.Page, x0: float, y0: float, col_widths: list[float], row_heights: list[float], data: list[list[str]]) -> None:
    total_w = sum(col_widths)
    total_h = sum(row_heights)
    # Draw horizontal grid lines
    y = y0
    for rh in row_heights:
        page.draw_line((x0, y), (x0 + total_w, y), color=(0, 0, 0), width=0.8)
        y += rh
    page.draw_line((x0, y0 + total_h), (x0 + total_w, y0 + total_h), color=(0, 0, 0), width=0.8)

    # Draw vertical grid lines
    x = x0
    for cw in col_widths:
        page.draw_line((x, y0), (x, y0 + total_h), color=(0, 0, 0), width=0.8)
        x += cw
    page.draw_line((x0 + total_w, y0), (x0 + total_w, y0 + total_h), color=(0, 0, 0), width=0.8)

    # Insert cell text
    y = y0
    for r_idx, row in enumerate(data):
        x = x0
        for c_idx, cell_text in enumerate(row):
            if cell_text:
                page.insert_text((x + 6, y + row_heights[r_idx] * 0.65), cell_text, fontsize=10, fontname="helv")
            x += col_widths[c_idx]
        y += row_heights[r_idx]


def _make_native_table_pdf(path: Path) -> None:
    doc = fitz.open()
    page = doc.new_page(width=595, height=842)
    page.insert_text((45, 55), "SHIPPING INSTRUCTION - CONTAINER MANIFEST", fontsize=13, fontname="helv")
    page.insert_text((45, 85), "BOOKING NO: YMLU88776655", fontsize=11, fontname="helv")
    page.insert_text((45, 105), "SHIPPER: FORMOSA EXPORT CORP.", fontsize=11, fontname="helv")
    page.insert_text((45, 125), "CONSIGNEE: PACIFIC IMPORT INC.", fontsize=11, fontname="helv")
    page.insert_text((45, 145), "PORT OF LOADING: KAOHSIUNG", fontsize=11, fontname="helv")
    page.insert_text((45, 165), "PORT OF DISCHARGE: LOS ANGELES", fontsize=11, fontname="helv")

    table_data = [
        ["CONTAINER NO.", "TYPE", "GROSS WEIGHT"],
        ["TGHU1234567", "40HQ", "18500 KGS"],
        ["MSCU7654321", "20GP", "12400 KGS"],
    ]
    _draw_table(page, 45, 210, [180, 110, 150], [28, 28, 28], table_data)
    page.insert_text((45, 340), "REMARKS: CLEAN ON BOARD", fontsize=10, fontname="helv")

    doc.save(str(path))
    doc.close()


def _make_multipage_pdf(path: Path) -> None:
    doc = fitz.open()
    p1 = doc.new_page(width=595, height=842)
    p1.insert_text((50, 60), "PAGE 1 OF 2 - SHIPPING INSTRUCTION", fontsize=12, fontname="helv")
    p1.insert_text((50, 90), "BOOKING NO: HLCU99887766", fontsize=11, fontname="helv")
    p1.insert_text((50, 115), "SHIPPER: TAIWAN LOGISTICS CO.", fontsize=11, fontname="helv")
    p1.insert_text((50, 140), "CONSIGNEE: EURO TRADE GMBH", fontsize=11, fontname="helv")

    p2 = doc.new_page(width=595, height=842)
    p2.insert_text((50, 60), "PAGE 2 OF 2 - CONTAINER DETAILS", fontsize=12, fontname="helv")
    _draw_table(
        p2,
        50,
        100,
        [180, 110, 150],
        [28, 28],
        [
            ["CONTAINER NO.", "TYPE", "GROSS WEIGHT"],
            ["HLXU4455667", "40HQ", "21000 KGS"],
        ],
    )
    doc.save(str(path))
    doc.close()


def _make_merged_table_pdf(path: Path) -> None:
    doc = fitz.open()
    page = doc.new_page(width=595, height=842)
    page.insert_text((45, 55), "MERGED CELL TABLE SAMPLE", fontsize=12, fontname="helv")

    # Draw a 3-row x 3-col table where row 1 cols 2-3 are merged (colspan=2)
    x0, y0 = 45, 100
    xs = [x0, x0 + 170, x0 + 290, x0 + 440]
    ys = [y0, y0 + 28, y0 + 56, y0 + 84]

    # Outer border
    page.draw_rect(fitz.Rect(xs[0], ys[0], xs[3], ys[3]), color=(0, 0, 0), width=0.8)
    # Horizontal inner lines
    page.draw_line((xs[0], ys[1]), (xs[3], ys[1]), color=(0, 0, 0), width=0.8)
    page.draw_line((xs[0], ys[2]), (xs[3], ys[2]), color=(0, 0, 0), width=0.8)
    # Vertical inner lines (col 1->2 full height; col 2->3 starts at row 2 so row 1 cols 2-3 are merged)
    page.draw_line((xs[1], ys[0]), (xs[1], ys[3]), color=(0, 0, 0), width=0.8)
    page.draw_line((xs[2], ys[1]), (xs[2], ys[3]), color=(0, 0, 0), width=0.8)

    page.insert_text((xs[0] + 6, ys[0] + 18), "CONTAINER NO.", fontsize=10, fontname="helv")
    page.insert_text((xs[1] + 6, ys[0] + 18), "EQUIPMENT & WEIGHT", fontsize=10, fontname="helv")
    page.insert_text((xs[0] + 6, ys[1] + 18), "TGHU1234567", fontsize=10, fontname="helv")
    page.insert_text((xs[1] + 6, ys[1] + 18), "40HQ", fontsize=10, fontname="helv")
    page.insert_text((xs[2] + 6, ys[1] + 18), "19200 KGS", fontsize=10, fontname="helv")
    page.insert_text((xs[0] + 6, ys[2] + 18), "CMAU9876543", fontsize=10, fontname="helv")
    page.insert_text((xs[1] + 6, ys[2] + 18), "20GP", fontsize=10, fontname="helv")
    page.insert_text((xs[2] + 6, ys[2] + 18), "11500 KGS", fontsize=10, fontname="helv")

    doc.save(str(path))
    doc.close()


def _make_scanned_pdf(path: Path, with_red_stamp: bool = False) -> None:
    """Create an image-only (no native text layer) scanned PDF in full RGB color."""
    width_px, height_px = 1200, 1600
    img = np.full((height_px, width_px, 3), 255, dtype=np.uint8)

    font = cv2.FONT_HERSHEY_SIMPLEX
    lines = [
        (80, 120, "SHIPPING INSTRUCTION SCANNED", 1.1, 2),
        (80, 210, "BOOKING NO: YMLU55443322", 0.95, 2),
        (80, 280, "SHIPPER: OCEAN STAR TRADING LTD", 0.95, 2),
        (80, 350, "CONSIGNEE: WEST COAST LOGISTICS", 0.95, 2),
        (80, 420, "PORT OF LOADING: KAOHSIUNG", 0.95, 2),
        (80, 490, "PORT OF DISCHARGE: LOS ANGELES", 0.95, 2),
    ]
    for x, y, txt, scale, thick in lines:
        cv2.putText(img, txt, (x, y), font, scale, (20, 20, 20), thick, cv2.LINE_AA)

    # Draw a crisp bordered table for OpenCV + OCR table extraction testing
    tx0, ty0 = 80, 580
    col_x = [tx0, tx0 + 380, tx0 + 620, tx0 + 980]
    row_y = [ty0, ty0 + 80, ty0 + 160]
    for rx in col_x:
        cv2.line(img, (rx, row_y[0]), (rx, row_y[-1]), (0, 0, 0), 3)
    for ry in row_y:
        cv2.line(img, (col_x[0], ry), (col_x[-1], ry), (0, 0, 0), 3)

    cells = [
        ["CONTAINER NO", "TYPE", "GROSS WEIGHT"],
        ["TGHU1234567", "40HQ", "18500 KGS"],
    ]
    for r_i, row_vals in enumerate(cells):
        for c_i, val in enumerate(row_vals):
            cv2.putText(
                img,
                val,
                (col_x[c_i] + 18, row_y[r_i] + 52),
                font,
                0.85,
                (10, 10, 10),
                2,
                cv2.LINE_AA,
            )

    if with_red_stamp:
        # Red circular stamp (BGR -> (0, 0, 220))
        cv2.circle(img, (950, 250), 95, (30, 30, 210), 4, cv2.LINE_AA)
        cv2.putText(img, "APPROVED", (880, 260), font, 0.75, (30, 30, 210), 2, cv2.LINE_AA)

    ok, png_buf = cv2.imencode(".png", img)
    if not ok:
        raise RuntimeError("Failed to encode synthetic scanned image.")

    doc = fitz.open()
    page = doc.new_page(width=595, height=793)
    page.insert_image(page.rect, stream=png_buf.tobytes())
    doc.save(str(path))
    doc.close()


def _make_email_plain(path: Path) -> None:
    msg = EmailMessage()
    msg["Subject"] = "SI for Booking YMLU12345678"
    msg["From"] = "shipper@abctrading.example"
    msg["To"] = "docs@carrier.example"
    msg["Date"] = "Wed, 18 Nov 2026 10:00:00 +0800"
    msg["Message-ID"] = "<si-plain-001@abctrading.example>"
    msg.set_content(
        "Dear Team,\n\n"
        "Please find our Shipping Instruction details below:\n"
        "BOOKING NO: YMLU12345678\n"
        "SHIPPER: ABC TRADING CO., LTD\n"
        "CONSIGNEE: XYZ COMPANY LTD\n"
        "PORT OF LOADING: KAOHSIUNG\n"
        "PORT OF DISCHARGE: LOS ANGELES\n"
        "CONTAINER: TGHU1234567 / 40HQ / 18500 KGS\n\n"
        "Best regards,\n"
        "Operations\n"
    )
    path.write_bytes(msg.as_bytes())


def _make_email_html_table(path: Path) -> None:
    msg = EmailMessage()
    msg["Subject"] = "HTML SI Table - Booking YMLU88776655"
    msg["From"] = "ops@formosa.example"
    msg["To"] = "si@carrier.example"
    msg["Cc"] = "manager@formosa.example"
    msg["Date"] = "Wed, 18 Nov 2026 11:30:00 +0800"
    msg["Message-ID"] = "<si-html-002@formosa.example>"
    msg.set_content("Fallback plain body.")
    html_body = """
    <html>
      <head>
        <style>body { font-family: Arial; }</style>
        <script>alert('xss');</script>
      </head>
      <body>
        <p onclick="evil()">BOOKING NO: YMLU88776655</p>
        <p>SHIPPER: FORMOSA EXPORT CORP.</p>
        <p>CONSIGNEE: PACIFIC IMPORT INC.</p>
        <img src="https://tracker.example/pixel.gif" width="1" height="1" />
        <table border="1">
          <tr><th>CONTAINER NO.</th><th>TYPE</th><th>GROSS WEIGHT</th></tr>
          <tr><td>TGHU1234567</td><td>40HQ</td><td>18500 KGS</td></tr>
          <tr><td>MSCU7654321</td><td>20GP</td><td>12400 KGS</td></tr>
        </table>
      </body>
    </html>
    """
    msg.add_alternative(html_body, subtype="html")
    path.write_bytes(msg.as_bytes())


def _make_email_reply_history(path: Path) -> None:
    msg = EmailMessage()
    msg["Subject"] = "Re: Booking YMLU12345678 Weight Update"
    msg["From"] = "shipper@abctrading.example"
    msg["To"] = "docs@carrier.example"
    msg["Date"] = "Wed, 18 Nov 2026 14:00:00 +0800"
    msg["Message-ID"] = "<si-reply-003@abctrading.example>"
    msg.set_content("Updated gross weight is 19000 KGS.")
    html_body = """
    <html><body>
      <div>Hi Team,</div>
      <div>Please update gross weight for TGHU1234567 to 19000 KGS.</div>
      <blockquote class="gmail_quote">
        <p>On Tue, 17 Nov 2026 ops wrote:</p>
        <p>Previous weight was 18500 KGS.</p>
      </blockquote>
    </body></html>
    """
    msg.add_alternative(html_body, subtype="html")
    path.write_bytes(msg.as_bytes())


def _make_email_with_attachments(path: Path, pdf_path: Path, message_id: str, include_unsupported: bool = True) -> None:
    msg = EmailMessage()
    msg["Subject"] = "Attached SI PDF"
    msg["From"] = "forwarder@logistics.example"
    msg["To"] = "docs@carrier.example"
    msg["Date"] = "Wed, 18 Nov 2026 15:00:00 +0800"
    msg["Message-ID"] = message_id
    msg.set_content("Please process the attached Shipping Instruction PDF.")

    msg.add_attachment(
        pdf_path.read_bytes(),
        maintype="application",
        subtype="pdf",
        filename="shipping_instruction.pdf",
    )
    if include_unsupported:
        msg.add_attachment(
            b"PK\x03\x04dummy-zip-content",
            maintype="application",
            subtype="zip",
            filename="archive_extra.zip",
        )
    path.write_bytes(msg.as_bytes())


def generate_all_fixtures(fixtures_root: Path) -> dict[str, Path]:
    pdf_native_dir = fixtures_root / "pdf_native"
    pdf_scanned_dir = fixtures_root / "pdf_scanned"
    email_dir = fixtures_root / "email"
    for d in (pdf_native_dir, pdf_scanned_dir, email_dir):
        d.mkdir(parents=True, exist_ok=True)

    paths = {
        "native_simple": pdf_native_dir / "si_native_simple.pdf",
        "native_table": pdf_native_dir / "si_native_table.pdf",
        "multipage": pdf_native_dir / "si_multipage.pdf",
        "merged_table": pdf_native_dir / "si_merged_table.pdf",
        "corrupted_pdf": pdf_native_dir / "corrupted.pdf",
        "scanned_clear": pdf_scanned_dir / "si_scanned_clear.pdf",
        "scanned_stamp": pdf_scanned_dir / "si_scanned_stamp.pdf",
        "email_plain": email_dir / "si_plain.eml",
        "email_html_table": email_dir / "si_html_table.eml",
        "email_reply_history": email_dir / "si_reply_history.eml",
        "email_with_attachments": email_dir / "si_with_attachments.eml",
        "email_forwarded_same_att": email_dir / "si_forwarded_same_attachment.eml",
    }

    _make_native_simple_pdf(paths["native_simple"])
    _make_native_table_pdf(paths["native_table"])
    _make_multipage_pdf(paths["multipage"])
    _make_merged_table_pdf(paths["merged_table"])
    paths["corrupted_pdf"].write_bytes(b"%PDF-1.4 THIS IS CORRUPTED GARBAGE BYTES NOT A REAL PDF")

    _make_scanned_pdf(paths["scanned_clear"], with_red_stamp=False)
    _make_scanned_pdf(paths["scanned_stamp"], with_red_stamp=True)

    _make_email_plain(paths["email_plain"])
    _make_email_html_table(paths["email_html_table"])
    _make_email_reply_history(paths["email_reply_history"])
    _make_email_with_attachments(
        paths["email_with_attachments"],
        paths["native_table"],
        message_id="<si-att-004@logistics.example>",
        include_unsupported=True,
    )
    _make_email_with_attachments(
        paths["email_forwarded_same_att"],
        paths["native_table"],
        message_id="<si-att-fwd-005@logistics.example>",
        include_unsupported=False,
    )

    return paths


if __name__ == "__main__":
    repo_root = Path(__file__).resolve().parents[2]
    generated = generate_all_fixtures(repo_root / "tests" / "fixtures")
    for k, p in generated.items():
        print(f"Generated {k}: {p}")
