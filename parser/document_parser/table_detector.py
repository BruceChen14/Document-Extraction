from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any, Optional
import cv2
import numpy as np

from document_parser.geometry import (
    bbox_center_inside,
    normalize_bbox,
    normalize_polygon,
)
from document_parser.ocr_adapter import OcrLine


@dataclass
class DetectedCell:
    row: int          # 1-based
    col: int          # 1-based
    rowspan: int
    colspan: int
    bbox_norm: list[float]
    text: str
    source_method: str
    ocr_confidence: Optional[float] = None
    polygon_norm: Optional[list[list[float]]] = None


@dataclass
class DetectedTable:
    table_index: int  # 1-based on page
    bbox_norm: list[float]
    cells: list[DetectedCell] = field(default_factory=list)


def extract_native_pdf_tables(page: Any) -> list[DetectedTable]:
    """
    Extract structured tables from a PyMuPDF page using page.find_tables().
    Preserves row, col, rowspan, colspan and normalized bbox [x0, y0, x1, y1].
    """
    rect = page.rect
    page_w, page_h = float(rect.width), float(rect.height)
    ox, oy = float(rect.x0), float(rect.y0)

    try:
        finder = page.find_tables()
    except Exception:
        return []

    if not finder or not finder.tables:
        return []

    detected_tables: list[DetectedTable] = []
    for t_idx, tbl in enumerate(finder.tables, start=1):
        tb = tbl.bbox
        table_bbox_norm = normalize_bbox(tb[0] - ox, tb[1] - oy, tb[2] - ox, tb[3] - oy, page_w, page_h)

        # Build grid of cells from tbl.rows -> row.cells (each cell is (x0, y0, x1, y1) or None)
        extracted_text = tbl.extract() or []
        rows = getattr(tbl, "rows", None) or []

        if not rows or not extracted_text:
            continue

        # Collect canonical column X boundaries and row Y boundaries from all non-null cells
        x_coords: list[float] = []
        y_coords: list[float] = []
        for row_obj in rows:
            for cell_rect in getattr(row_obj, "cells", []) or []:
                if cell_rect is not None:
                    x_coords.extend([float(cell_rect[0]), float(cell_rect[2])])
                    y_coords.extend([float(cell_rect[1]), float(cell_rect[3])])

        def _dedup_coords(vals: list[float], tol: float = 2.0) -> list[float]:
            if not vals:
                return []
            s = sorted(vals)
            out = [s[0]]
            for v in s[1:]:
                if v - out[-1] > tol:
                    out.append(v)
            return out

        col_bounds = _dedup_coords(x_coords)
        row_bounds = _dedup_coords(y_coords)

        def _count_span(start_v: float, end_v: float, bounds: list[float], tol: float = 2.0) -> int:
            if len(bounds) < 2:
                return 1
            count = 0
            for i in range(len(bounds) - 1):
                mid = (bounds[i] + bounds[i + 1]) / 2.0
                if (start_v - tol) <= mid <= (end_v + tol):
                    count += 1
            return max(1, count)

        # Map unique cell rectangles to detect merged cells (rowspan / colspan)
        cell_spans: dict[tuple[float, float, float, float], dict[str, Any]] = {}
        for r_idx, row_obj in enumerate(rows, start=1):
            row_cells = getattr(row_obj, "cells", []) or []
            for c_idx, cell_rect in enumerate(row_cells, start=1):
                if cell_rect is None:
                    continue
                key = tuple(round(float(v), 2) for v in cell_rect)
                if key not in cell_spans:
                    cell_text = ""
                    if r_idx - 1 < len(extracted_text) and c_idx - 1 < len(extracted_text[r_idx - 1]):
                        raw_val = extracted_text[r_idx - 1][c_idx - 1]
                        cell_text = str(raw_val).strip() if raw_val is not None else ""
                    if not cell_text:
                        # Fallback: directly clip text from the cell rectangle
                        import fitz
                        clip_rect = fitz.Rect(cell_rect)
                        cell_text = page.get_text("text", clip=clip_rect).strip()

                    colspan = _count_span(float(cell_rect[0]), float(cell_rect[2]), col_bounds)
                    rowspan = _count_span(float(cell_rect[1]), float(cell_rect[3]), row_bounds)

                    cell_spans[key] = {
                        "min_r": r_idx,
                        "min_c": c_idx,
                        "rowspan": rowspan,
                        "colspan": colspan,
                        "rect": cell_rect,
                        "text": " ".join(cell_text.split()),
                    }

        cells: list[DetectedCell] = []
        sorted_entries = sorted(cell_spans.values(), key=lambda e: (e["min_r"], e["min_c"]))
        for entry in sorted_entries:
            cr = entry["rect"]
            cb_norm = normalize_bbox(cr[0] - ox, cr[1] - oy, cr[2] - ox, cr[3] - oy, page_w, page_h)
            cells.append(
                DetectedCell(
                    row=entry["min_r"],
                    col=entry["min_c"],
                    rowspan=entry["rowspan"],
                    colspan=entry["colspan"],
                    bbox_norm=cb_norm,
                    text=entry["text"],
                    source_method="PDF_NATIVE",
                )
            )

        if cells:
            detected_tables.append(
                DetectedTable(
                    table_index=t_idx,
                    bbox_norm=table_bbox_norm,
                    cells=cells,
                )
            )

    return detected_tables


def _cluster_positions(values: list[int], tolerance: int = 8) -> list[int]:
    if not values:
        return []
    sorted_vals = sorted(values)
    clusters: list[list[int]] = [[sorted_vals[0]]]
    for v in sorted_vals[1:]:
        if v - clusters[-1][-1] <= tolerance:
            clusters[-1].append(v)
        else:
            clusters.append([v])
    return [int(round(sum(c) / len(c))) for c in clusters]


def extract_scanned_tables_from_image(
    rgb_image: np.ndarray,
    ocr_lines: list[OcrLine],
) -> tuple[list[DetectedTable], set[int]]:
    """
    Detect bordered tables on a scanned RGB page image using OpenCV line morphology,
    and map OCR lines into structured (row, col) cells without downloading extra models.
    Returns (detected_tables, used_ocr_line_indices).
    """
    h, w = rgb_image.shape[:2]
    gray = cv2.cvtColor(rgb_image, cv2.COLOR_RGB2GRAY)
    binary = cv2.adaptiveThreshold(
        ~gray, 255, cv2.ADAPTIVE_THRESH_MEAN_C, cv2.THRESH_BINARY, 15, -2
    )

    horiz_scale = max(25, w // 25)
    vert_scale = max(25, h // 40)

    horiz_kernel = cv2.getStructuringElement(cv2.MORPH_RECT, (horiz_scale, 1))
    vert_kernel = cv2.getStructuringElement(cv2.MORPH_RECT, (1, vert_scale))

    horiz_lines = cv2.morphologyEx(binary, cv2.MORPH_OPEN, horiz_kernel)
    vert_lines = cv2.morphologyEx(binary, cv2.MORPH_OPEN, vert_kernel)

    table_mask = cv2.add(horiz_lines, vert_lines)
    table_mask = cv2.dilate(table_mask, cv2.getStructuringElement(cv2.MORPH_RECT, (3, 3)), iterations=1)

    contours, _ = cv2.findContours(table_mask, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)

    table_regions: list[tuple[int, int, int, int]] = []
    for cnt in contours:
        x, y, cw, ch = cv2.boundingRect(cnt)
        if cw < w * 0.18 or ch < 40:
            continue
        # Verify region contains both horizontal and vertical line intersections
        roi_h = horiz_lines[y : y + ch, x : x + cw]
        roi_v = vert_lines[y : y + ch, x : x + cw]
        joints = cv2.bitwise_and(roi_h, roi_v)
        joint_contours, _ = cv2.findContours(joints, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        if len(joint_contours) >= 6:  # At least a 2x2 grid (3x3 = 9, or 2x2 = 6+ joints)
            table_regions.append((x, y, x + cw, y + ch))

    table_regions.sort(key=lambda r: (r[1], r[0]))

    detected_tables: list[DetectedTable] = []
    used_indices: set[int] = set()

    for t_idx, (tx0, ty0, tx1, ty1) in enumerate(table_regions, start=1):
        roi_h = horiz_lines[ty0:ty1, tx0:tx1]
        roi_v = vert_lines[ty0:ty1, tx0:tx1]

        # Project horizontal and vertical lines to find row and column boundaries
        row_proj = np.where(np.sum(roi_h > 0, axis=1) > (tx1 - tx0) * 0.35)[0].tolist()
        col_proj = np.where(np.sum(roi_v > 0, axis=0) > (ty1 - ty0) * 0.35)[0].tolist()

        ys = _cluster_positions([ty0 + r for r in row_proj], tolerance=10)
        xs = _cluster_positions([tx0 + c for c in col_proj], tolerance=10)

        if len(ys) < 2 or len(xs) < 2:
            continue

        num_cols = len(xs) - 1
        num_rows = len(ys) - 1
        region_height_ratio = (ty1 - ty0) / float(max(h, 1))

        # Avoid collapsing a full-page boxed shipping form (1-2 wide columns covering most of the page)
        # into giant merged cells; keep individual OCR lines as distinct blocks instead.
        if region_height_ratio > 0.65 and num_cols <= 2:
            continue

        if num_cols < 2 or num_rows < 2:
            continue

        table_bbox_norm = normalize_bbox(tx0, ty0, tx1, ty1, w, h)
        cells: list[DetectedCell] = []

        for r_idx in range(len(ys) - 1):
            cy0, cy1 = ys[r_idx], ys[r_idx + 1]
            if cy1 - cy0 < 8:
                continue
            for c_idx in range(len(xs) - 1):
                cx0, cx1 = xs[c_idx], xs[c_idx + 1]
                if cx1 - cx0 < 8:
                    continue

                cell_norm = normalize_bbox(cx0, cy0, cx1, cy1, w, h)
                matched_lines: list[OcrLine] = []
                for li, ln in enumerate(ocr_lines):
                    if li in used_indices:
                        continue
                    ln_norm = normalize_bbox(*ln.bbox_px, w, h)
                    if bbox_center_inside(ln_norm, cell_norm, margin=0.004):
                        matched_lines.append(ln)
                        used_indices.add(li)

                matched_lines.sort(key=lambda ln: (ln.bbox_px[1], ln.bbox_px[0]))
                cell_text = " ".join(ln.text for ln in matched_lines).strip()
                avg_conf = (
                    round(sum(ln.confidence for ln in matched_lines) / len(matched_lines), 4)
                    if matched_lines
                    else None
                )
                poly_norm = (
                    normalize_polygon(matched_lines[0].polygon_px, w, h)
                    if len(matched_lines) == 1 and matched_lines[0].polygon_px
                    else None
                )

                cells.append(
                    DetectedCell(
                        row=r_idx + 1,
                        col=c_idx + 1,
                        rowspan=1,
                        colspan=1,
                        bbox_norm=cell_norm,
                        text=cell_text,
                        source_method="OCR",
                        ocr_confidence=avg_conf,
                        polygon_norm=poly_norm,
                    )
                )

        if cells:
            detected_tables.append(
                DetectedTable(
                    table_index=t_idx,
                    bbox_norm=table_bbox_norm,
                    cells=cells,
                )
            )

    return detected_tables, used_indices
