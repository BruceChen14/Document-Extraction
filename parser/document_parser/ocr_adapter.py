from __future__ import annotations

import os
from dataclasses import dataclass
from typing import Any, Optional
import cv2
import numpy as np

from document_parser.config import ParserConfig


@dataclass
class OcrLine:
    text: str
    confidence: float
    bbox_px: tuple[float, float, float, float]  # x0, y0, x1, y1 in ORIGINAL image pixels
    polygon_px: Optional[list[list[float]]] = None  # 4-point polygon in ORIGINAL image pixels
    sort_y: float = 0.0  # upright vertical reading order coordinate
    sort_x: float = 0.0  # upright horizontal reading order coordinate
    detected_angle: int = 0


def _build_inverse_rotation_matrix(orig_w: int, orig_h: int, angle: int) -> Optional[np.ndarray]:
    """
    Build the exact inverse of PaddleX's warp_image.rotate_image(image, angle)
    so coordinates detected in the upright rotated image map back precisely
    onto the original unrotated PDF page image.
    """
    if angle not in (90, 180, 270):
        return None
    center = (orig_w / 2.0, orig_h / 2.0)
    mat = cv2.getRotationMatrix2D(center, float(angle), 1.0)
    cos = abs(mat[0, 0])
    sin = abs(mat[0, 1])
    new_w = int((orig_h * sin) + (orig_w * cos))
    new_h = int((orig_h * cos) + (orig_w * sin))
    mat[0, 2] += (new_w - orig_w) / 2.0
    mat[1, 2] += (new_h - orig_h) / 2.0
    return cv2.invertAffineTransform(mat)


def _transform_points(points: list[list[float]], inv_mat: np.ndarray, orig_w: int, orig_h: int) -> list[list[float]]:
    out: list[list[float]] = []
    for px, py in points:
        ox = float(inv_mat[0, 0] * px + inv_mat[0, 1] * py + inv_mat[0, 2])
        oy = float(inv_mat[1, 0] * px + inv_mat[1, 1] * py + inv_mat[1, 2])
        ox = max(0.0, min(float(orig_w), ox))
        oy = max(0.0, min(float(orig_h), oy))
        out.append([ox, oy])
    return out


class PaddleOcrAdapter:
    """
    Wrapper around PaddleOCR 3.3.2 (PaddleX v3 architecture).
    - Reuses locally cached models in ~/.paddlex/official_models (including PP-LCNet_x1_0_doc_ori).
    - Disables model source network checks via PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK.
    - Uses .predict() API instead of deprecated .ocr().
    - Handles sideways/upside-down scanned pages automatically and inverse-maps coordinates
      back onto the original PDF page coordinate system.
    """

    def __init__(self, config: ParserConfig) -> None:
        self._config = config
        self._engine: Any = None

    def _ensure_engine(self) -> Any:
        if self._engine is not None:
            return self._engine

        os.environ["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True"
        os.environ["DISABLE_MODEL_SOURCE_CHECK"] = "True"

        from paddleocr import PaddleOCR

        self._engine = PaddleOCR(
            use_doc_orientation_classify=self._config.ocr_use_doc_orientation,
            use_doc_unwarping=self._config.ocr_use_doc_unwarping,
            use_textline_orientation=self._config.ocr_use_textline_orientation,
            text_detection_model_name=self._config.ocr_det_model,
            text_recognition_model_name=self._config.ocr_rec_model,
        )
        return self._engine

    def recognize_rgb_image(self, rgb_image: np.ndarray) -> list[OcrLine]:
        """
        Run OCR on an RGB numpy array (H, W, 3) uint8.
        Preserves RGB color information per spec 4.2.3.
        """
        if rgb_image is None or rgb_image.size == 0:
            return []

        orig_h, orig_w = rgb_image.shape[:2]

        # PaddleOCR / OpenCV expects BGR when given ndarray; convert RGB -> BGR without losing color
        if rgb_image.ndim == 3 and rgb_image.shape[2] == 3:
            bgr_image = rgb_image[:, :, ::-1].copy()
        else:
            bgr_image = rgb_image

        engine = self._ensure_engine()
        results = list(engine.predict(bgr_image))
        lines: list[OcrLine] = []

        for res in results:
            prep = res.get("doc_preprocessor_res") or {}
            detected_angle = int(prep.get("angle") or 0)
            if detected_angle < 0:
                detected_angle = 0
            inv_mat = _build_inverse_rotation_matrix(orig_w, orig_h, detected_angle)

            rec_texts = res.get("rec_texts") or []
            rec_scores = res.get("rec_scores") or []
            rec_boxes = res.get("rec_boxes")
            rec_polys = res.get("rec_polys") or res.get("dt_polys") or []

            for i, text in enumerate(rec_texts):
                cleaned = str(text).strip()
                if not cleaned:
                    continue

                score = float(rec_scores[i]) if i < len(rec_scores) else 0.0

                poly_upright: Optional[list[list[float]]] = None
                if i < len(rec_polys) and rec_polys[i] is not None:
                    raw_poly = rec_polys[i]
                    poly_upright = [[float(p[0]), float(p[1])] for p in raw_poly]

                if rec_boxes is not None and i < len(rec_boxes):
                    box = rec_boxes[i]
                    ux0, uy0, ux1, uy1 = float(box[0]), float(box[1]), float(box[2]), float(box[3])
                elif poly_upright:
                    xs = [p[0] for p in poly_upright]
                    ys = [p[1] for p in poly_upright]
                    ux0, uy0, ux1, uy1 = min(xs), min(ys), max(xs), max(ys)
                else:
                    continue

                if inv_mat is not None:
                    corners_upright = poly_upright or [
                        [ux0, uy0], [ux1, uy0], [ux1, uy1], [ux0, uy1]
                    ]
                    poly_orig = _transform_points(corners_upright, inv_mat, orig_w, orig_h)
                    oxs = [p[0] for p in poly_orig]
                    oys = [p[1] for p in poly_orig]
                    bbox_px = (min(oxs), min(oys), max(oxs), max(oys))
                    polygon_px = poly_orig
                else:
                    bbox_px = (ux0, uy0, ux1, uy1)
                    polygon_px = poly_upright

                lines.append(
                    OcrLine(
                        text=cleaned,
                        confidence=round(score, 4),
                        bbox_px=bbox_px,
                        polygon_px=polygon_px,
                        sort_y=uy0,
                        sort_x=ux0,
                        detected_angle=detected_angle,
                    )
                )

        # Sort in natural upright reading order (top-to-bottom, left-to-right)
        lines.sort(key=lambda ln: (round(ln.sort_y / 14.0), ln.sort_x))
        return lines
