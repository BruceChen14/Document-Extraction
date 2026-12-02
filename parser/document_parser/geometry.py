from __future__ import annotations

from typing import Sequence


def clamp01(value: float) -> float:
    if value < 0.0:
        return 0.0
    if value > 1.0:
        return 1.0
    return round(float(value), 6)


def normalize_bbox(
    x0: float,
    y0: float,
    x1: float,
    y1: float,
    page_width: float,
    page_height: float,
) -> list[float]:
    """Normalize a top-left origin bbox into [0.0, 1.0] coordinates."""
    if page_width <= 0 or page_height <= 0:
        raise ValueError(f"Invalid page dimensions: width={page_width}, height={page_height}")

    nx0 = clamp01(min(x0, x1) / page_width)
    ny0 = clamp01(min(y0, y1) / page_height)
    nx1 = clamp01(max(x0, x1) / page_width)
    ny1 = clamp01(max(y0, y1) / page_height)
    return [nx0, ny0, nx1, ny1]


def normalize_polygon(
    points: Sequence[Sequence[float]],
    page_width: float,
    page_height: float,
) -> list[list[float]]:
    """Normalize an N-point polygon into [[x, y], ...] in [0.0, 1.0]."""
    if page_width <= 0 or page_height <= 0:
        raise ValueError(f"Invalid page dimensions: width={page_width}, height={page_height}")
    return [
        [clamp01(pt[0] / page_width), clamp01(pt[1] / page_height)]
        for pt in points
    ]


def bbox_from_polygon(points: Sequence[Sequence[float]]) -> tuple[float, float, float, float]:
    xs = [float(p[0]) for p in points]
    ys = [float(p[1]) for p in points]
    return min(xs), min(ys), max(xs), max(ys)


def bbox_iou(a: Sequence[float], b: Sequence[float]) -> float:
    """Intersection over Union for two [x0, y0, x1, y1] boxes."""
    ix0 = max(a[0], b[0])
    iy0 = max(a[1], b[1])
    ix1 = min(a[2], b[2])
    iy1 = min(a[3], b[3])
    iw = max(0.0, ix1 - ix0)
    ih = max(0.0, iy1 - iy0)
    inter = iw * ih
    if inter <= 0.0:
        return 0.0
    area_a = max(0.0, (a[2] - a[0]) * (a[3] - a[1]))
    area_b = max(0.0, (b[2] - b[0]) * (b[3] - b[1]))
    denom = area_a + area_b - inter
    return inter / denom if denom > 0.0 else 0.0


def bbox_center_inside(inner: Sequence[float], outer: Sequence[float], margin: float = 0.002) -> bool:
    """Check if the center of `inner` lies inside `outer` (with small tolerance)."""
    cx = (inner[0] + inner[2]) / 2.0
    cy = (inner[1] + inner[3]) / 2.0
    return (
        (outer[0] - margin) <= cx <= (outer[2] + margin)
        and (outer[1] - margin) <= cy <= (outer[3] + margin)
    )


def bbox_overlap_ratio(inner: Sequence[float], outer: Sequence[float]) -> float:
    """Fraction of `inner` area that overlaps with `outer`."""
    ix0 = max(inner[0], outer[0])
    iy0 = max(inner[1], outer[1])
    ix1 = min(inner[2], outer[2])
    iy1 = min(inner[3], outer[3])
    iw = max(0.0, ix1 - ix0)
    ih = max(0.0, iy1 - iy0)
    inter = iw * ih
    inner_area = max(0.0, (inner[2] - inner[0]) * (inner[3] - inner[1]))
    if inner_area <= 0.0:
        return 0.0
    return inter / inner_area
