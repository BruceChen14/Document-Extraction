from __future__ import annotations

from dataclasses import dataclass, field


@dataclass
class QualityThresholds:
    """Configurable thresholds for deciding when native PDF text requires OCR fallback."""
    min_valid_chars_per_page: int = 25
    min_printable_ratio: float = 0.85
    max_replacement_char_ratio: float = 0.02
    max_control_char_ratio: float = 0.05
    max_image_coverage_without_text: float = 0.60
    min_chars_for_high_image_page: int = 80


@dataclass
class ParserConfig:
    dpi: int = 300
    enable_ocr_fallback: bool = True
    force_ocr: bool = False
    ocr_det_model: str = "PP-OCRv5_server_det"
    ocr_rec_model: str = "PP-OCRv5_server_rec"
    ocr_use_doc_orientation: bool = True
    ocr_use_doc_unwarping: bool = False
    ocr_use_textline_orientation: bool = False
    quality: QualityThresholds = field(default_factory=QualityThresholds)
    supported_attachment_extensions: tuple[str, ...] = (
        ".pdf",
        ".docx",
        ".eml",
        ".msg",
        ".png",
        ".jpg",
        ".jpeg",
        ".tif",
        ".tiff",
    )
