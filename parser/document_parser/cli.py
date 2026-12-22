from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Optional

from document_parser.config import ParserConfig
from document_parser.docx_parser import parse_docx_document
from document_parser.email_parser import parse_eml_document
from document_parser.msg_parser import parse_msg_document
from document_parser.pdf_parser import (
    FileCorruptedError,
    parse_image_document,
    parse_pdf_document,
)
from schemas.document_representation import DocumentRepresentation

EXIT_OK = 0
EXIT_GENERAL_ERROR = 1
EXIT_UNSUPPORTED_FILE = 2
EXIT_FILE_CORRUPTED = 3
EXIT_OCR_FAILED = 4


class UnsupportedFileTypeError(ValueError):
    """Raised when the input file extension is not supported."""


def parse_document(
    input_path: str | Path,
    doc_id: str,
    target_schema: str = "SI_V1",
    schema_version: str = "1.0",
    source_type: Optional[str] = None,
    attachments_dir: Optional[str | Path] = None,
    config: Optional[ParserConfig] = None,
) -> DocumentRepresentation:
    path = Path(input_path)
    if not path.exists() or not path.is_file():
        raise FileCorruptedError(f"Input file not found: '{path}'")

    ext = path.suffix.lower()
    if ext == ".pdf":
        return parse_pdf_document(
            file_path=path,
            doc_id=doc_id,
            target_schema=target_schema,
            schema_version=schema_version,
            requested_source_type=source_type,
            config=config,
        )
    if ext == ".eml":
        return parse_eml_document(
            file_path=path,
            doc_id=doc_id,
            target_schema=target_schema,
            schema_version=schema_version,
            attachments_dir=attachments_dir,
            config=config,
        )
    if ext == ".msg":
        return parse_msg_document(
            file_path=path,
            doc_id=doc_id,
            target_schema=target_schema,
            schema_version=schema_version,
            attachments_dir=attachments_dir,
            config=config,
        )
    if ext == ".docx":
        return parse_docx_document(
            file_path=path,
            doc_id=doc_id,
            target_schema=target_schema,
            schema_version=schema_version,
            requested_source_type=source_type,
            config=config,
        )
    if ext in {".png", ".jpg", ".jpeg", ".tif", ".tiff"}:
        return parse_image_document(
            file_path=path,
            doc_id=doc_id,
            target_schema=target_schema,
            schema_version=schema_version,
            requested_source_type=source_type,
            config=config,
        )

    raise UnsupportedFileTypeError(
        f"Unsupported file extension '{ext}'. Supported types: .pdf, .docx, .eml, .msg, .png, .jpg, .jpeg, .tif, .tiff."
    )


def _emit_error(error_code: str, message: str) -> None:
    payload = {"error_code": error_code, "message": message}
    sys.stderr.write(json.dumps(payload, ensure_ascii=False) + "\n")


def main(argv: Optional[list[str]] = None) -> int:
    parser = argparse.ArgumentParser(
        description="Document Extraction V1 Python Parser CLI -> DocumentRepresentation.json"
    )
    parser.add_argument("--input", required=True, help="Path to source file (.pdf, .eml, image)")
    parser.add_argument("--output", required=True, help="Path to output DocumentRepresentation JSON file")
    parser.add_argument("--doc-id", required=True, help="Document ID assigned by C# Orchestrator")
    parser.add_argument("--target-schema", default="SI_V1", help="Target extraction schema")
    parser.add_argument("--schema-version", default="1.0", help="Target schema version")
    parser.add_argument("--source-type", default=None, help="Optional source_type hint (e.g., EMAIL_ATTACHMENT)")
    parser.add_argument("--attachments-dir", default=None, help="Directory to write extracted email attachments")
    parser.add_argument("--dpi", type=int, default=300, help="Rendering DPI for scanned PDFs")
    parser.add_argument("--disable-ocr-fallback", action="store_true", help="Disable OCR fallback for low-quality PDFs")
    parser.add_argument("--force-ocr", action="store_true", help="Force OCR on all PDF pages")

    args = parser.parse_args(argv)

    cfg = ParserConfig(
        dpi=args.dpi,
        enable_ocr_fallback=not args.disable_ocr_fallback,
        force_ocr=args.force_ocr,
    )

    try:
        repr_obj = parse_document(
            input_path=args.input,
            doc_id=args.doc_id,
            target_schema=args.target_schema,
            schema_version=args.schema_version,
            source_type=args.source_type,
            attachments_dir=args.attachments_dir,
            config=cfg,
        )
    except UnsupportedFileTypeError as exc:
        _emit_error("UNSUPPORTED_FILE_TYPE", str(exc))
        return EXIT_UNSUPPORTED_FILE
    except FileCorruptedError as exc:
        _emit_error("FILE_CORRUPTED", str(exc))
        return EXIT_FILE_CORRUPTED
    except Exception as exc:
        _emit_error("OCR_FAILED" if "paddle" in str(exc).lower() else "PARSER_ERROR", str(exc))
        return EXIT_OCR_FAILED if "paddle" in str(exc).lower() else EXIT_GENERAL_ERROR

    out_path = Path(args.output)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(
        repr_obj.model_dump_json(indent=2),
        encoding="utf-8",
    )

    # Emit compact summary to stdout for caller logging
    summary = {
        "status": "OK",
        "doc_id": repr_obj.doc_id,
        "source_type": repr_obj.source_type,
        "pages": len(repr_obj.pages),
        "attachments": len(repr_obj.attachments),
        "warnings": repr_obj.warnings,
        "output": str(out_path),
    }
    sys.stdout.write(json.dumps(summary, ensure_ascii=False) + "\n")
    return EXIT_OK
