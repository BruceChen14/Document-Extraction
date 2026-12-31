import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

PARSER_ROOT = Path(__file__).resolve().parents[1]
if str(PARSER_ROOT) not in sys.path:
    sys.path.insert(0, str(PARSER_ROOT))

from docx import Document as DocxDocument
from document_parser.cli import parse_document
from document_parser.msg_parser import parse_msg_document
from document_parser.pdf_parser import FileCorruptedError


class _FakeMsgAttachment:
    def __init__(self, filename: str, data: bytes, mimetype: str = "application/pdf"):
        self.longFilename = filename
        self.shortFilename = filename
        self.data = data
        self.mimetype = mimetype


class _FakeMsg:
    def __init__(self):
        self.subject = "FW: DG Booking Request UN 1993"
        self.sender = "ops@shipper.com"
        self.to = "dg@carrier.com"
        self.cc = "team@carrier.com"
        self.date = "2026-12-22 10:00:00"
        self.messageId = "<msg-v23-001@shipper.com>"
        self.htmlBody = None
        self.body = (
            "Please find attached DG booking form.\n"
            "BOOKING NO: DG-2026-01\n"
            "-----Original Message-----\n"
            "From: old@shipper.com\n"
            "Sent: yesterday\n"
            "Old quoted booking no: OLD-999\n"
        )
        self.attachments = [
            _FakeMsgAttachment("dg_form.pdf", b"%PDF-1.4 fake-pdf-bytes"),
            _FakeMsgAttachment("notes.docx", b"PK\x03\x04 fake-docx-bytes", "application/vnd.openxmlformats-officedocument.wordprocessingml.document"),
            _FakeMsgAttachment("macro.exe", b"MZ bad-exe"),
        ]

    def close(self):
        pass


class TestDocxAndMsgParser(unittest.TestCase):
    def test_docx_native_paragraphs_and_table_order(self):
        with tempfile.TemporaryDirectory() as tmp:
            docx_path = Path(tmp) / "dg_booking.docx"
            doc = DocxDocument()
            doc.add_paragraph("DANGEROUS GOODS BOOKING REQUEST")
            doc.add_paragraph("BOOKING NO: DG-2026-9901")
            doc.add_paragraph("SHIPPER: FORMOSA CHEMICALS LTD.")

            tbl = doc.add_table(rows=2, cols=3)
            tbl.cell(0, 0).text = "UN NO."
            tbl.cell(0, 1).text = "IMDG CLASS"
            tbl.cell(0, 2).text = "GROSS WEIGHT"
            tbl.cell(1, 0).text = "UN 1993"
            tbl.cell(1, 1).text = "3"
            tbl.cell(1, 2).text = "500 KGS"

            doc.add_paragraph("24H EMERGENCY CONTACT: +886-900-123-456")
            doc.save(str(docx_path))

            repr_obj = parse_document(
                input_path=docx_path,
                doc_id="DOC-DOCX-001",
                target_schema="DG_BOOKING_V1",
                schema_version="1.0",
            )

            self.assertEqual(repr_obj.source_type, "DOCX")
            self.assertEqual(len(repr_obj.pages), 1)
            self.assertEqual(repr_obj.pages[0].source_method, "DOCX_NATIVE")

            blocks = repr_obj.pages[0].blocks
            block_ids = [b.block_id for b in blocks]
            self.assertIn("W_B001", block_ids)
            self.assertIn("W_T1_R1_C1", block_ids)
            self.assertIn("W_T1_R2_C1", block_ids)
            self.assertIn("W_B004", block_ids)

            # Verify reading order preserves paragraph -> table -> trailing paragraph
            order_map = {b.block_id: b.reading_order for b in blocks}
            self.assertLess(order_map["W_B003"], order_map["W_T1_R1_C1"])
            self.assertLess(order_map["W_T1_R2_C3"], order_map["W_B004"])

            cell_un = next(b for b in blocks if b.block_id == "W_T1_R2_C1")
            self.assertEqual(cell_un.text, "UN 1993")
            self.assertEqual(cell_un.table_id, "W_T1")
            self.assertEqual(cell_un.row, 2)
            self.assertEqual(cell_un.col, 1)

    def test_docx_corrupted_raises_file_corrupted_error(self):
        with tempfile.TemporaryDirectory() as tmp:
            bad = Path(tmp) / "corrupted.docx"
            bad.write_bytes(b"not a valid zip or docx file")
            with self.assertRaises(FileCorruptedError):
                parse_document(bad, doc_id="DOC-BAD-DOCX")

    def test_msg_parser_extracts_headers_quote_separation_and_attachments(self):
        with tempfile.TemporaryDirectory() as tmp:
            msg_path = Path(tmp) / "sample.msg"
            msg_path.write_bytes(b"placeholder-msg-bytes")
            att_dir = Path(tmp) / "attachments"

            with patch("document_parser.msg_parser.extract_msg.Message", return_value=_FakeMsg()):
                repr_obj = parse_msg_document(
                    file_path=msg_path,
                    doc_id="DOC-MSG-001",
                    target_schema="AUTO",
                    attachments_dir=att_dir,
                )

            self.assertEqual(repr_obj.source_type, "EMAIL")
            self.assertIsNotNone(repr_obj.email)
            self.assertEqual(repr_obj.email.headers.subject, "FW: DG Booking Request UN 1993")
            self.assertIn("DG-2026-01", repr_obj.email.latest_body_text)
            self.assertIn("OLD-999", repr_obj.email.quoted_history_text)
            self.assertNotIn("OLD-999", repr_obj.email.latest_body_text)

            # Verify supported attachments (.pdf, .docx) saved and .exe skipped
            self.assertEqual(len(repr_obj.attachments), 3)
            supported = [a for a in repr_obj.attachments if a.is_supported]
            unsupported = [a for a in repr_obj.attachments if not a.is_supported]
            self.assertEqual(len(supported), 2)
            self.assertEqual(len(unsupported), 1)
            self.assertTrue(Path(supported[0].saved_path).exists())
            self.assertTrue(Path(supported[1].saved_path).exists())

    def test_msg_parser_falls_back_to_plain_body_when_html_decode_fails(self):
        class _BadHtmlMsg(_FakeMsg):
            @property
            def htmlBody(self):
                raise UnicodeDecodeError("cp949", b"\xb7", 0, 1, "incomplete multibyte sequence")

            @htmlBody.setter
            def htmlBody(self, _value):
                pass

        with tempfile.TemporaryDirectory() as tmp:
            msg_path = Path(tmp) / "kmtc_cp949.msg"
            msg_path.write_bytes(b"placeholder-msg-bytes")

            with patch("document_parser.msg_parser.extract_msg.Message", return_value=_BadHtmlMsg()):
                repr_obj = parse_msg_document(
                    file_path=msg_path,
                    doc_id="DOC-MSG-CP949",
                    target_schema="DG_REQUEST_V1",
                )

            self.assertEqual(repr_obj.source_type, "EMAIL")
            self.assertIn("DG-2026-01", repr_obj.email.latest_body_text)
            self.assertTrue(any("HTML body decode fallback" in w for w in repr_obj.warnings))


if __name__ == "__main__":
    unittest.main()
