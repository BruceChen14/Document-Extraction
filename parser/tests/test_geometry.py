from __future__ import annotations

import sys
import unittest
from pathlib import Path

PARSER_ROOT = Path(__file__).resolve().parents[1]
if str(PARSER_ROOT) not in sys.path:
    sys.path.insert(0, str(PARSER_ROOT))

from document_parser.config import QualityThresholds
from document_parser.geometry import (
    bbox_center_inside,
    bbox_iou,
    normalize_bbox,
    normalize_polygon,
)
from document_parser.quality import evaluate_native_text_quality


class TestGeometryAndQuality(unittest.TestCase):
    def test_normalize_bbox_basic_and_clamping(self) -> None:
        box = normalize_bbox(59.5, 84.2, 297.5, 168.4, 595.0, 842.0)
        self.assertEqual(box, [0.1, 0.1, 0.5, 0.2])

        clamped = normalize_bbox(-10.0, -5.0, 700.0, 900.0, 595.0, 842.0)
        self.assertEqual(clamped, [0.0, 0.0, 1.0, 1.0])

    def test_normalize_polygon(self) -> None:
        poly = normalize_polygon([[0, 0], [100, 0], [100, 50], [0, 50]], 200.0, 100.0)
        self.assertEqual(poly, [[0.0, 0.0], [0.5, 0.0], [0.5, 0.5], [0.0, 0.5]])

    def test_bbox_center_inside_and_iou(self) -> None:
        outer = [0.1, 0.1, 0.5, 0.5]
        inner = [0.2, 0.2, 0.3, 0.3]
        self.assertTrue(bbox_center_inside(inner, outer))
        self.assertGreater(bbox_iou(inner, outer), 0.0)
        self.assertEqual(bbox_iou([0.0, 0.0, 0.1, 0.1], [0.8, 0.8, 0.9, 0.9]), 0.0)

    def test_quality_accepts_good_native_text(self) -> None:
        q = evaluate_native_text_quality(
            raw_text="BOOKING NO: YMLU12345678\nSHIPPER: ABC TRADING CO., LTD\nCONSIGNEE: XYZ LTD",
            block_count=3,
            image_coverage_ratio=0.05,
            thresholds=QualityThresholds(),
        )
        self.assertTrue(q.is_acceptable)
        self.assertEqual(q.fallback_reasons, [])

    def test_quality_rejects_empty_or_garbled_or_image_page(self) -> None:
        q_empty = evaluate_native_text_quality("", 0, 0.95, QualityThresholds())
        self.assertFalse(q_empty.is_acceptable)
        self.assertIn("NO_NATIVE_TEXT", q_empty.fallback_reasons)

        q_garbled = evaluate_native_text_quality("ABCD" + ("\ufffd" * 20) + "EFGH12345678901234567890", 2, 0.0, QualityThresholds())
        self.assertFalse(q_garbled.is_acceptable)
        self.assertTrue(any("HIGH_REPLACEMENT_CHAR_RATIO" in r for r in q_garbled.fallback_reasons))

        q_img = evaluate_native_text_quality("Page 1 footer text only here!", 1, 0.92, QualityThresholds())
        self.assertFalse(q_img.is_acceptable)
        self.assertTrue(any("IMAGE_DOMINATED_PAGE" in r for r in q_img.fallback_reasons))


if __name__ == "__main__":
    unittest.main()
