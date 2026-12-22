from __future__ import annotations

import hashlib
from pathlib import Path
from typing import Optional

from docx import Document as DocxDocument
from docx.oxml.table import CT_Tbl
from docx.oxml.text.paragraph import CT_P
from docx.table import Table
from docx.text.paragraph import Paragraph

from document_parser.config import ParserConfig
from document_parser.pdf_parser import FileCorruptedError
from schemas.document_representation import (
    DocumentBlock,
    DocumentRepresentation,
    PageRepresentation,
)


def parse_docx_document(
    file_path: str | Path,
    doc_id: str,
    target_schema: str = "SI_V1",
    schema_version: str = "1.0",
    requested_source_type: Optional[str] = None,
    config: Optional[ParserConfig] = None,
) -> DocumentRepresentation:
    """
    Parse a native Microsoft Word (.docx) document into unified DocumentRepresentation:
    - Preserves exact reading order of interleaved paragraphs and tables.
    - Paragraphs -> W_B001, W_B002, ... (type="text", source_method="DOCX_NATIVE")
    - Table cells -> W_T1_R1_C1, ... (type="table_cell", table_id="W_T1", row, col, source_method="DOCX_NATIVE")
    """
    path = Path(file_path)
    if not path.exists() or not path.is_file():
        raise FileCorruptedError(f"DOCX file not found: '{path}'")

    raw_bytes = path.read_bytes()
    docx_sha256 = hashlib.sha256(raw_bytes).hexdigest()

    try:
        doc = DocxDocument(str(path))
    except Exception as exc:
        raise FileCorruptedError(f"Failed to open DOCX file '{path.name}': {exc}") from exc

    blocks: list[DocumentBlock] = []
    warnings: list[str] = []
    reading_order = 1
    block_seq = 1
    table_seq = 0

    # 1. Optional document headers (non-empty text only)
    for sec_idx, section in enumerate(doc.sections, start=1):
        try:
            header = section.header
            if header and not header.is_linked_to_previous:
                for p in header.paragraphs:
                    txt = (p.text or "").strip()
                    if txt:
                        blocks.append(
                            DocumentBlock(
                                block_id=f"W_H{sec_idx}_B{block_seq:03d}",
                                type="header",
                                text=txt,
                                reading_order=reading_order,
                                bbox=None,
                                source_method="DOCX_NATIVE",
                            )
                        )
                        block_seq += 1
                        reading_order += 1
        except Exception:
            pass

    # 2. Traverse body children in exact document XML order (Paragraphs + Tables)
    body = doc.element.body
    for child in body.iterchildren():
        if isinstance(child, CT_P):
            para = Paragraph(child, doc)
            txt = (para.text or "").strip()
            if not txt:
                continue
            blocks.append(
                DocumentBlock(
                    block_id=f"W_B{block_seq:03d}",
                    type="text",
                    text=txt,
                    reading_order=reading_order,
                    bbox=None,
                    source_method="DOCX_NATIVE",
                )
            )
            block_seq += 1
            reading_order += 1

        elif isinstance(child, CT_Tbl):
            table_seq += 1
            table_id = f"W_T{table_seq}"
            table = Table(child, doc)

            for r_idx, row in enumerate(table.rows, start=1):
                # Track seen underlying XML cell elements to avoid emitting duplicated horizontally merged cells
                seen_tc = set()
                c_idx = 0
                for cell in row.cells:
                    tc_id = id(cell._tc)
                    if tc_id in seen_tc:
                        continue
                    seen_tc.add(tc_id)
                    c_idx += 1

                    # Collapse multi-paragraph cell text cleanly
                    cell_lines = [p.text.strip() for p in cell.paragraphs if p.text and p.text.strip()]
                    cell_text = " ".join(cell_lines).strip()
                    if not cell_text:
                        continue

                    colspan = 1
                    try:
                        grid_span = cell._tc.tcPr.gridSpan if cell._tc.tcPr is not None else None
                        if grid_span is not None and grid_span.val:
                            colspan = max(1, int(grid_span.val))
                    except Exception:
                        colspan = 1

                    blocks.append(
                        DocumentBlock(
                            block_id=f"{table_id}_R{r_idx}_C{c_idx}",
                            type="table_cell",
                            text=cell_text,
                            reading_order=reading_order,
                            bbox=None,
                            source_method="DOCX_NATIVE",
                            table_id=table_id,
                            row=r_idx,
                            col=c_idx,
                            rowspan=1,
                            colspan=colspan,
                        )
                    )
                    reading_order += 1

    if not blocks:
        warnings.append("DOCX document contained no extractable paragraph or table text.")

    effective_source = "EMAIL_ATTACHMENT" if requested_source_type == "EMAIL_ATTACHMENT" else "DOCX"

    page = PageRepresentation(
        page_num=1,
        width_points=595.0,
        height_points=842.0,
        rotation=0,
        coordinate_system="NORMALIZED_TOP_LEFT",
        source_method="DOCX_NATIVE",
        blocks=blocks,
    )

    return DocumentRepresentation(
        representation_version="1.0",
        doc_id=doc_id,
        source_type=effective_source,
        target_schema=target_schema,
        schema_version=schema_version,
        pages=[page],
        email=None,
        attachments=[],
        warnings=warnings,
        metadata={
            "docx_sha256": docx_sha256,
            "paragraph_blocks": sum(1 for b in blocks if b.type != "table_cell"),
            "table_count": table_seq,
            "table_cell_blocks": sum(1 for b in blocks if b.type == "table_cell"),
        },
    )
