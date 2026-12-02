from __future__ import annotations

import sys
import unittest
from pathlib import Path

PARSER_ROOT = Path(__file__).resolve().parents[1]
REPO_ROOT = PARSER_ROOT.parent
FIXTURES = REPO_ROOT / "tests" / "fixtures"
if str(PARSER_ROOT) not in sys.path:
    sys.path.insert(0, str(PARSER_ROOT))

from document_parser.pdf_parser import FileCorruptedError, parse_pdf_document


class TestPdfParser(unittest.TestCase):
    def test_native_simple_pdf(self) -> None:
        repr_doc = parse_pdf_document(
            FIXTURES / "pdf_native" / "si_native_simple.pdf",
            doc_id="DOC-TEST-NATIVE-01",
        )
        self.assertEqual(repr_doc.source_type, "PDF_NATIVE")
        self.assertEqual(len(repr_doc.pages), 1)
        page = repr_doc.pages[0]
        self.assertEqual(page.coordinate_system, "NORMALIZED_TOP_LEFT")
        self.assertEqual(page.source_method, "PDF_NATIVE")
        self.assertGreaterEqual(len(page.blocks), 5)

        block_ids = [b.block_id for b in page.blocks]
        self.assertEqual(len(block_ids), len(set(block_ids)), "Block IDs must be unique")
        self.assertTrue(all(b.block_id.startswith("P1_B") for b in page.blocks))

        full_text = "\n".join(b.text for b in page.blocks)
        self.assertIn("YMLU12345678", full_text)
        self.assertIn("KAOHSIUNG", full_text)

        for b in page.blocks:
            self.assertIsNotNone(b.bbox)
            assert b.bbox is not None
            self.assertTrue(all(0.0 <= c <= 1.0 for c in b.bbox))

    def test_native_table_pdf_no_duplication(self) -> None:
        repr_doc = parse_pdf_document(
            FIXTURES / "pdf_native" / "si_native_table.pdf",
            doc_id="DOC-TEST-TABLE-01",
        )
        page = repr_doc.pages[0]
        table_cells = [b for b in page.blocks if b.type == "table_cell"]
        text_blocks = [b for b in page.blocks if b.type == "text"]

        self.assertGreaterEqual(len(table_cells), 9)
        self.assertTrue(any(c.text == "TGHU1234567" and c.row == 2 and c.col == 1 for c in table_cells))
        self.assertTrue(any(c.text == "40HQ" and c.row == 2 and c.col == 2 for c in table_cells))
        self.assertTrue(any(c.text == "18500 KGS" and c.row == 2 and c.col == 3 for c in table_cells))

        # Ensure container number inside table is NOT duplicated as a plain text block
        text_only_concat = "\n".join(b.text for b in text_blocks)
        self.assertNotIn("TGHU1234567", text_only_concat)
        self.assertIn("YMLU88776655", text_only_concat)
        self.assertIn("CLEAN ON BOARD", text_only_concat)

    def test_multipage_pdf(self) -> None:
        repr_doc = parse_pdf_document(
            FIXTURES / "pdf_native" / "si_multipage.pdf",
            doc_id="DOC-TEST-MULTI-01",
        )
        self.assertEqual(len(repr_doc.pages), 2)
        self.assertTrue(all(b.block_id.startswith("P1_") for b in repr_doc.pages[0].blocks))
        self.assertTrue(all(b.block_id.startswith("P2_") for b in repr_doc.pages[1].blocks))
        p2_cells = [b for b in repr_doc.pages[1].blocks if b.type == "table_cell"]
        self.assertTrue(any(c.text == "HLXU4455667" for c in p2_cells))

    def test_merged_table_pdf_preserves_colspan(self) -> None:
        repr_doc = parse_pdf_document(
            FIXTURES / "pdf_native" / "si_merged_table.pdf",
            doc_id="DOC-TEST-MERGED-01",
        )
        cells = [b for b in repr_doc.pages[0].blocks if b.type == "table_cell"]
        merged_header = [c for c in cells if "EQUIPMENT" in c.text]
        self.assertEqual(len(merged_header), 1)
        self.assertEqual(merged_header[0].colspan, 2)
        self.assertEqual(merged_header[0].row, 1)

    def test_corrupted_pdf_raises_error(self) -> None:
        with self.assertRaises(FileCorruptedError):
            parse_pdf_document(
                FIXTURES / "pdf_native" / "corrupted.pdf",
                doc_id="DOC-TEST-BAD-01",
            )


if __name__ == "__main__":
    unittest.main()
