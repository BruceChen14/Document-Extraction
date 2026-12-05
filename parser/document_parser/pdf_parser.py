from __future__ import annotations

from pathlib import Path
from typing import Optional
import fitz
import numpy as np
from PIL import Image

from document_parser.config import ParserConfig
from document_parser.geometry import (
    bbox_center_inside,
    bbox_overlap_ratio,
    normalize_bbox,
    normalize_polygon,
)
from document_parser.ocr_adapter import PaddleOcrAdapter
from document_parser.quality import evaluate_native_text_quality
from document_parser.table_detector import (
    DetectedTable,
    extract_native_pdf_tables,
    extract_scanned_tables_from_image,
)
from schemas.document_representation import (
    DocumentBlock,
    DocumentRepresentation,
    PageRepresentation,
)


class FileCorruptedError(RuntimeError):
    """Raised when a PDF or image file cannot be opened or is corrupted."""


def _compute_image_coverage(page: fitz.Page) -> float:
    page_area = float(page.rect.width * page.rect.height)
    if page_area <= 0:
        return 0.0
    covered = 0.0
    try:
        for img_info in page.get_image_info():
            bbox = img_info.get("bbox")
            if not bbox:
                continue
            ix0, iy0, ix1, iy1 = bbox
            w = max(0.0, min(ix1, page.rect.x1) - max(ix0, page.rect.x0))
            h = max(0.0, min(iy1, page.rect.y1) - max(iy0, page.rect.y0))
            covered += w * h
    except Exception:
        return 0.0
    return min(1.0, covered / page_area)


def _extract_native_text_lines(page: fitz.Page) -> list[tuple[str, list[float]]]:
    """
    Extract native text lines with normalized top-left bboxes.
    Handles CropBox and Rotation via page.rect coordinates.
    """
    rect = page.rect
    page_w, page_h = float(rect.width), float(rect.height)
    ox, oy = float(rect.x0), float(rect.y0)

    text_dict = page.get_text("dict", flags=fitz.TEXTFLAGS_TEXT)
    lines_out: list[tuple[str, list[float]]] = []

    for blk in text_dict.get("blocks", []):
        if blk.get("type") != 0:
            continue
        for line in blk.get("lines", []):
            spans = line.get("spans", [])
            line_text = "".join(sp.get("text", "") for sp in spans).strip()
            if not line_text:
                continue
            lb = line.get("bbox")
            if not lb:
                continue
            norm_box = normalize_bbox(
                lb[0] - ox, lb[1] - oy, lb[2] - ox, lb[3] - oy, page_w, page_h
            )
            lines_out.append((line_text, norm_box))

    return lines_out


def _assemble_page_blocks(
    page_num: int,
    text_items: list[dict],
    tables: list[DetectedTable],
) -> list[DocumentBlock]:
    """
    Combine text items and table cells into a unified list of DocumentBlocks
    with deterministic Block IDs (P{page}_B{seq:02d}, P{page}_T{t}_R{r}_C{c})
    and top-to-bottom reading_order.
    """
    # Filter out text items that fall inside any table bbox to prevent duplication
    table_bboxes = [t.bbox_norm for t in tables]
    non_table_texts: list[dict] = []
    for item in text_items:
        tb = item["bbox"]
        inside_table = any(
            bbox_center_inside(tb, tbox, margin=0.002)
            or bbox_overlap_ratio(tb, tbox) >= 0.65
            for tbox in table_bboxes
        )
        if not inside_table:
            non_table_texts.append(item)

    # Create sortable layout entries (either a single text line or an entire table)
    entries: list[tuple[float, float, str, object]] = []
    for item in non_table_texts:
        sy = item.get("sort_y", item["bbox"][1] * 1000.0)
        sx = item.get("sort_x", item["bbox"][0] * 1000.0)
        entries.append((round(float(sy) / 14.0), float(sx), "text", item))
    for tbl in tables:
        entries.append((round(tbl.bbox_norm[1] * 1000.0 / 14.0), tbl.bbox_norm[0] * 1000.0, "table", tbl))

    entries.sort(key=lambda e: (e[0], e[1]))

    blocks: list[DocumentBlock] = []
    reading_order = 1
    text_seq = 1

    for _, _, kind, payload in entries:
        if kind == "text":
            item = payload  # type: ignore[assignment]
            blocks.append(
                DocumentBlock(
                    block_id=f"P{page_num}_B{text_seq:02d}",
                    type="text",
                    text=item["text"],
                    reading_order=reading_order,
                    bbox=item["bbox"],
                    polygon=item.get("polygon"),
                    source_method=item["source_method"],
                    ocr_confidence=item.get("ocr_confidence"),
                )
            )
            text_seq += 1
            reading_order += 1
        else:
            tbl = payload  # type: ignore[assignment]
            table_id = f"P{page_num}_T{tbl.table_index}"
            for cell in tbl.cells:
                if not cell.text:
                    continue
                blocks.append(
                    DocumentBlock(
                        block_id=f"{table_id}_R{cell.row}_C{cell.col}",
                        type="table_cell",
                        text=cell.text,
                        reading_order=reading_order,
                        bbox=cell.bbox_norm,
                        polygon=cell.polygon_norm,
                        source_method=cell.source_method,
                        ocr_confidence=cell.ocr_confidence,
                        table_id=table_id,
                        row=cell.row,
                        col=cell.col,
                        rowspan=cell.rowspan,
                        colspan=cell.colspan,
                    )
                )
                reading_order += 1

    return blocks


def _render_page_rgb(page: fitz.Page, dpi: int) -> np.ndarray:
    """Render a PDF page to an RGB numpy array without converting to grayscale."""
    pix = page.get_pixmap(dpi=dpi, colorspace=fitz.csRGB, alpha=False)
    arr = np.frombuffer(pix.samples, dtype=np.uint8).reshape(pix.height, pix.width, 3)
    return arr.copy()


def parse_pdf_document(
    file_path: str | Path,
    doc_id: str,
    target_schema: str = "SI_V1",
    schema_version: str = "1.0",
    requested_source_type: Optional[str] = None,
    config: Optional[ParserConfig] = None,
    ocr_adapter: Optional[PaddleOcrAdapter] = None,
) -> DocumentRepresentation:
    cfg = config or ParserConfig()
    ocr = ocr_adapter or PaddleOcrAdapter(cfg)
    path = Path(file_path)

    try:
        pdf = fitz.open(str(path))
    except Exception as exc:
        raise FileCorruptedError(f"Failed to open PDF file '{path.name}': {exc}") from exc

    if pdf.is_encrypted:
        pdf.close()
        raise FileCorruptedError(f"PDF file '{path.name}' is encrypted and cannot be parsed.")

    if len(pdf) == 0:
        pdf.close()
        raise FileCorruptedError(f"PDF file '{path.name}' contains 0 pages.")

    pages_repr: list[PageRepresentation] = []
    warnings: list[str] = []
    ocr_page_count = 0
    native_page_count = 0

    try:
        for idx in range(len(pdf)):
            page = pdf[idx]
            page_num = idx + 1
            rect = page.rect
            page_w, page_h = float(rect.width), float(rect.height)
            rotation = int(page.rotation)

            raw_text = page.get_text("text") or ""
            native_lines = _extract_native_text_lines(page)
            img_coverage = _compute_image_coverage(page)
            quality = evaluate_native_text_quality(
                raw_text=raw_text,
                block_count=len(native_lines),
                image_coverage_ratio=img_coverage,
                thresholds=cfg.quality,
            )

            use_ocr = cfg.force_ocr or (
                not quality.is_acceptable and cfg.enable_ocr_fallback
            )

            if not use_ocr:
                native_page_count += 1
                tables = extract_native_pdf_tables(page)
                text_items = [
                    {
                        "text": txt,
                        "bbox": box,
                        "polygon": None,
                        "source_method": "PDF_NATIVE",
                        "ocr_confidence": None,
                    }
                    for txt, box in native_lines
                ]
                blocks = _assemble_page_blocks(page_num, text_items, tables)
                if not quality.is_acceptable:
                    warnings.append(
                        f"Page {page_num}: PDF_TEXT_QUALITY_LOW ({', '.join(quality.fallback_reasons)}) but OCR fallback disabled."
                    )
                page_method = "PDF_NATIVE"
            else:
                ocr_page_count += 1
                if not cfg.force_ocr and quality.fallback_reasons:
                    warnings.append(
                        f"Page {page_num}: triggered OCR fallback ({', '.join(quality.fallback_reasons)})."
                    )
                rgb_img = _render_page_rgb(page, dpi=cfg.dpi)
                img_h, img_w = rgb_img.shape[:2]
                ocr_lines = ocr.recognize_rgb_image(rgb_img)

                tables, used_indices = extract_scanned_tables_from_image(rgb_img, ocr_lines)
                text_items = []
                for li, ln in enumerate(ocr_lines):
                    if li in used_indices:
                        continue
                    text_items.append(
                        {
                            "text": ln.text,
                            "bbox": normalize_bbox(*ln.bbox_px, img_w, img_h),
                            "polygon": (
                                normalize_polygon(ln.polygon_px, img_w, img_h)
                                if ln.polygon_px
                                else None
                            ),
                            "source_method": "OCR",
                            "ocr_confidence": ln.confidence,
                            "sort_y": ln.sort_y,
                            "sort_x": ln.sort_x,
                        }
                    )
                blocks = _assemble_page_blocks(page_num, text_items, tables)
                page_method = "OCR"

            pages_repr.append(
                PageRepresentation(
                    page_num=page_num,
                    width_points=round(page_w, 2),
                    height_points=round(page_h, 2),
                    rotation=rotation,
                    coordinate_system="NORMALIZED_TOP_LEFT",
                    source_method=page_method,
                    quality_metrics=quality,
                    blocks=blocks,
                )
            )
    finally:
        pdf.close()

    # Determine final effective source_type
    if requested_source_type == "EMAIL_ATTACHMENT":
        effective_source_type = "EMAIL_ATTACHMENT"
    elif ocr_page_count > 0 and native_page_count == 0:
        effective_source_type = "PDF_SCANNED"
    else:
        effective_source_type = "PDF_NATIVE"

    return DocumentRepresentation(
        representation_version="1.0",
        doc_id=doc_id,
        source_type=effective_source_type,  # type: ignore[arg-type]
        target_schema=target_schema,
        schema_version=schema_version,
        pages=pages_repr,
        email=None,
        attachments=[],
        warnings=warnings,
        metadata={
            "page_count": len(pages_repr),
            "native_pages": native_page_count,
            "ocr_pages": ocr_page_count,
            "dpi": cfg.dpi,
        },
    )


def parse_image_document(
    file_path: str | Path,
    doc_id: str,
    target_schema: str = "SI_V1",
    schema_version: str = "1.0",
    requested_source_type: Optional[str] = None,
    config: Optional[ParserConfig] = None,
    ocr_adapter: Optional[PaddleOcrAdapter] = None,
) -> DocumentRepresentation:
    cfg = config or ParserConfig()
    ocr = ocr_adapter or PaddleOcrAdapter(cfg)
    path = Path(file_path)

    try:
        with Image.open(path) as im:
            rgb_im = im.convert("RGB")
            rgb_arr = np.array(rgb_im, dtype=np.uint8)
    except Exception as exc:
        raise FileCorruptedError(f"Failed to open image file '{path.name}': {exc}") from exc

    img_h, img_w = rgb_arr.shape[:2]
    ocr_lines = ocr.recognize_rgb_image(rgb_arr)
    tables, used_indices = extract_scanned_tables_from_image(rgb_arr, ocr_lines)

    text_items = []
    for li, ln in enumerate(ocr_lines):
        if li in used_indices:
            continue
        text_items.append(
            {
                "text": ln.text,
                "bbox": normalize_bbox(*ln.bbox_px, img_w, img_h),
                "polygon": (
                    normalize_polygon(ln.polygon_px, img_w, img_h)
                    if ln.polygon_px
                    else None
                ),
                "source_method": "OCR",
                "ocr_confidence": ln.confidence,
            }
        )

    blocks = _assemble_page_blocks(1, text_items, tables)
    page_repr = PageRepresentation(
        page_num=1,
        width_points=float(img_w),
        height_points=float(img_h),
        rotation=0,
        coordinate_system="NORMALIZED_TOP_LEFT",
        source_method="OCR",
        blocks=blocks,
    )

    effective_source_type = (
        "EMAIL_ATTACHMENT" if requested_source_type == "EMAIL_ATTACHMENT" else "IMAGE"
    )

    return DocumentRepresentation(
        representation_version="1.0",
        doc_id=doc_id,
        source_type=effective_source_type,  # type: ignore[arg-type]
        target_schema=target_schema,
        schema_version=schema_version,
        pages=[page_repr],
        email=None,
        attachments=[],
        warnings=[],
        metadata={"image_width": img_w, "image_height": img_h},
    )
