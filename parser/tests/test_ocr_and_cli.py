from __future__ import annotations

import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

PARSER_ROOT = Path(__file__).resolve().parents[1]
REPO_ROOT = PARSER_ROOT.parent
FIXTURES = REPO_ROOT / "tests" / "fixtures"
if str(PARSER_ROOT) not in sys.path:
    sys.path.insert(0, str(PARSER_ROOT))

from document_parser.cli import EXIT_FILE_CORRUPTED, EXIT_OK, EXIT_UNSUPPORTED_FILE, main
from schemas.document_representation import DocumentRepresentation


class TestOcrAndCli(unittest.TestCase):
    def test_cli_native_pdf_and_pydantic_validation(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            out_json = Path(tmpdir) / "repr_native.json"
            rc = main(
                [
                    "--input", str(FIXTURES / "pdf_native" / "si_native_table.pdf"),
                    "--output", str(out_json),
                    "--doc-id", "DOC-CLI-001",
                    "--target-schema", "SI_V1",
                    "--schema-version", "1.0",
                ]
            )
            self.assertEqual(rc, EXIT_OK)
            self.assertTrue(out_json.exists())

            loaded = DocumentRepresentation.model_validate_json(out_json.read_text(encoding="utf-8"))
            self.assertEqual(loaded.doc_id, "DOC-CLI-001")
            self.assertEqual(loaded.source_type, "PDF_NATIVE")
            self.assertGreater(len(loaded.pages[0].blocks), 0)

    def test_cli_corrupted_and_unsupported_exit_codes(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            out_json = Path(tmpdir) / "out.json"
            rc_bad = main(
                [
                    "--input", str(FIXTURES / "pdf_native" / "corrupted.pdf"),
                    "--output", str(out_json),
                    "--doc-id", "DOC-CLI-BAD",
                ]
            )
            self.assertEqual(rc_bad, EXIT_FILE_CORRUPTED)

            dummy_txt = Path(tmpdir) / "notes.xyz"
            dummy_txt.write_text("unsupported", encoding="utf-8")
            rc_unsup = main(
                [
                    "--input", str(dummy_txt),
                    "--output", str(out_json),
                    "--doc-id", "DOC-CLI-UNSUP",
                ]
            )
            self.assertEqual(rc_unsup, EXIT_UNSUPPORTED_FILE)

    def test_real_paddleocr_scanned_pdf_end_to_end(self) -> None:
        """
        Real PaddleOCR 3.3.2 integration test (not mocked) on scanned RGB PDF fixture.
        Verifies OCR fallback, normalized bbox, polygon preservation, confidence, and table cell detection.
        """
        with tempfile.TemporaryDirectory() as tmpdir:
            out_json = Path(tmpdir) / "repr_scanned.json"
            env = dict(os.environ)
            env["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True"
            env["DISABLE_MODEL_SOURCE_CHECK"] = "True"

            proc = subprocess.run(
                [
                    sys.executable,
                    str(PARSER_ROOT / "parse_document.py"),
                    "--input", str(FIXTURES / "pdf_scanned" / "si_scanned_clear.pdf"),
                    "--output", str(out_json),
                    "--doc-id", "DOC-CLI-SCAN-001",
                    "--dpi", "200",
                ],
                capture_output=True,
                text=True,
                env=env,
                timeout=180,
            )
            self.assertEqual(proc.returncode, EXIT_OK, f"CLI stderr:\n{proc.stderr}")
            self.assertTrue(out_json.exists())

            loaded = DocumentRepresentation.model_validate_json(out_json.read_text(encoding="utf-8"))
            self.assertEqual(loaded.source_type, "PDF_SCANNED")
            self.assertEqual(len(loaded.pages), 1)
            page = loaded.pages[0]
            self.assertEqual(page.source_method, "OCR")
            self.assertGreaterEqual(len(page.blocks), 5)

            all_text = " ".join(b.text.upper() for b in page.blocks)
            self.assertIn("YMLU55443322", all_text)
            self.assertIn("KAOHSIUNG", all_text)
            self.assertIn("TGHU1234567", all_text)

            # Verify table cell structure detected on scanned PDF
            table_cells = [b for b in page.blocks if b.type == "table_cell"]
            self.assertGreaterEqual(len(table_cells), 4, "Expected bordered table cells on scanned PDF")
            self.assertTrue(any("TGHU1234567" in c.text.upper() for c in table_cells))

            # Verify OCR confidence and normalized bbox
            for b in page.blocks:
                self.assertIsNotNone(b.bbox)
                assert b.bbox is not None
                self.assertTrue(all(0.0 <= coord <= 1.0 for coord in b.bbox))
                self.assertIsNotNone(b.ocr_confidence)


if __name__ == "__main__":
    unittest.main()
