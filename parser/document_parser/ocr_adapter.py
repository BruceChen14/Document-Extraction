from __future__ import annotations

import os
from dataclasses import dataclass
from typing import Any, Optional
import numpy as np

from document_parser.config import ParserConfig


@dataclass
class OcrLine:
    text: str
    confidence: float
    bbox_px: tuple[float, float, float, float]  # x0, y0, x1, y1 in image pixels
    polygon_px: Optional[list[list[float]]] = None  # 4-point polygon in image pixels


class PaddleOcrAdapter:
    """
    Wrapper around PaddleOCR 3.3.2 (PaddleX v3 architecture).
    - Reuses locally cached models in ~/.paddlex/official_models.
    - Disables model source network checks via PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK.
    - Uses .predict() API instead of deprecated .ocr().
    - Lazily initializes the engine only when OCR is actually needed.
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

        # PaddleOCR / OpenCV expects BGR when given ndarray; convert RGB -> BGR without losing color
        if rgb_image.ndim == 3 and rgb_image.shape[2] == 3:
            bgr_image = rgb_image[:, :, ::-1].copy()
        else:
            bgr_image = rgb_image

        engine = self._ensure_engine()
        results = list(engine.predict(bgr_image))
        lines: list[OcrLine] = []

        for res in results:
            rec_texts = res.get("rec_texts") or []
            rec_scores = res.get("rec_scores") or []
            rec_boxes = res.get("rec_boxes")
            rec_polys = res.get("rec_polys") or res.get("dt_polys") or []

            for i, text in enumerate(rec_texts):
                cleaned = str(text).strip()
                if not cleaned:
                    continue

                score = float(rec_scores[i]) if i < len(rec_scores) else 0.0

                poly_pts: Optional[list[list[float]]] = None
                if i < len(rec_polys) and rec_polys[i] is not None:
                    raw_poly = rec_polys[i]
                    poly_pts = [[float(p[0]), float(p[1])] for p in raw_poly]

                if rec_boxes is not None and i < len(rec_boxes):
                    box = rec_boxes[i]
                    bbox_px = (float(box[0]), float(box[1]), float(box[2]), float(box[3]))
                elif poly_pts:
                    xs = [p[0] for p in poly_pts]
                    ys = [p[1] for p in poly_pts]
                    bbox_px = (min(xs), min(ys), max(xs), max(ys))
                else:
                    continue

                lines.append(
                    OcrLine(
                        text=cleaned,
                        confidence=round(score, 4),
                        bbox_px=bbox_px,
                        polygon_px=poly_pts,
                    )
                )

        # Sort top-to-bottom, then left-to-right (tolerant row clustering)
        lines.sort(key=lambda ln: (round(ln.bbox_px[1] / 12.0), ln.bbox_px[0]))
        return lines
