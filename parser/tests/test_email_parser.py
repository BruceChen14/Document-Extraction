from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path

PARSER_ROOT = Path(__file__).resolve().parents[1]
REPO_ROOT = PARSER_ROOT.parent
FIXTURES = REPO_ROOT / "tests" / "fixtures"
if str(PARSER_ROOT) not in sys.path:
    sys.path.insert(0, str(PARSER_ROOT))

from document_parser.email_parser import parse_eml_document


class TestEmailParser(unittest.TestCase):
    def test_plain_text_email(self) -> None:
        repr_doc = parse_eml_document(
            FIXTURES / "email" / "si_plain.eml",
            doc_id="DOC-TEST-EML-01",
        )
        self.assertEqual(repr_doc.source_type, "EMAIL")
        self.assertIsNotNone(repr_doc.email)
        assert repr_doc.email is not None
        self.assertEqual(repr_doc.email.headers.message_id, "<si-plain-001@abctrading.example>")
        self.assertIn("YMLU12345678", repr_doc.email.latest_body_text)
        self.assertEqual(repr_doc.email.quoted_history_text, "")
        self.assertTrue(all(b.block_id.startswith("E_BODY_B") for b in repr_doc.email.blocks))

    def test_html_table_and_sanitization(self) -> None:
        repr_doc = parse_eml_document(
            FIXTURES / "email" / "si_html_table.eml",
            doc_id="DOC-TEST-EML-02",
        )
        assert repr_doc.email is not None
        sanitized = repr_doc.email.sanitized_html or ""
        self.assertNotIn("<script", sanitized.lower())
        self.assertNotIn("alert(", sanitized)
        self.assertNotIn("onclick", sanitized.lower())
        self.assertNotIn("tracker.example", sanitized)

        cells = [b for b in repr_doc.email.blocks if b.type == "table_cell"]
        self.assertEqual(len(cells), 9)
        self.assertTrue(any(c.block_id == "E_BODY_T1_R2_C1" and c.text == "TGHU1234567" for c in cells))
        self.assertTrue(any(c.block_id == "E_BODY_T1_R3_C3" and c.text == "12400 KGS" for c in cells))

    def test_reply_history_separation(self) -> None:
        repr_doc = parse_eml_document(
            FIXTURES / "email" / "si_reply_history.eml",
            doc_id="DOC-TEST-EML-03",
        )
        assert repr_doc.email is not None
        self.assertIn("19000 KGS", repr_doc.email.latest_body_text)
        self.assertNotIn("18500 KGS", repr_doc.email.latest_body_text)
        self.assertIn("18500 KGS", repr_doc.email.quoted_history_text)

        latest_blocks = [b for b in repr_doc.email.blocks if b.section == "LATEST_BODY"]
        quote_blocks = [b for b in repr_doc.email.blocks if b.section == "QUOTED_HISTORY"]
        self.assertGreater(len(latest_blocks), 0)
        self.assertGreater(len(quote_blocks), 0)
        self.assertTrue(all(b.block_id.startswith("E_QUOTE_B") for b in quote_blocks))

    def test_email_attachments_and_forwarded_idempotency(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            repr1 = parse_eml_document(
                FIXTURES / "email" / "si_with_attachments.eml",
                doc_id="DOC-TEST-EML-04",
                attachments_dir=Path(tmpdir) / "att1",
            )
            repr2 = parse_eml_document(
                FIXTURES / "email" / "si_forwarded_same_attachment.eml",
                doc_id="DOC-TEST-EML-05",
                attachments_dir=Path(tmpdir) / "att2",
            )

            # First email has 1 supported PDF + 1 unsupported ZIP
            self.assertEqual(len(repr1.attachments), 2)
            pdf_att1 = next(a for a in repr1.attachments if a.filename.endswith(".pdf"))
            zip_att1 = next(a for a in repr1.attachments if a.filename.endswith(".zip"))

            self.assertTrue(pdf_att1.is_supported)
            self.assertIsNotNone(pdf_att1.saved_path)
            self.assertTrue(Path(pdf_att1.saved_path).exists())

            self.assertFalse(zip_att1.is_supported)
            self.assertIsNotNone(zip_att1.unsupported_reason)
            self.assertIsNone(zip_att1.saved_path)

            # Forwarded email has identical PDF bytes (same sha256) but DIFFERENT suggested_idempotency_key
            pdf_att2 = repr2.attachments[0]
            self.assertEqual(pdf_att1.sha256, pdf_att2.sha256)
            self.assertNotEqual(pdf_att1.suggested_idempotency_key, pdf_att2.suggested_idempotency_key)


if __name__ == "__main__":
    unittest.main()
