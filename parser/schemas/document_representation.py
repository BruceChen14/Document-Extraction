from __future__ import annotations

from datetime import datetime, timezone
from typing import Any, Literal, Optional
from pydantic import BaseModel, Field, field_validator


class PageQualityMetrics(BaseModel):
    char_count: int = 0
    valid_char_count: int = 0
    printable_ratio: float = 1.0
    replacement_char_ratio: float = 0.0
    control_char_ratio: float = 0.0
    block_count: int = 0
    image_coverage_ratio: float = 0.0
    is_acceptable: bool = True
    fallback_reasons: list[str] = Field(default_factory=list)


class DocumentBlock(BaseModel):
    block_id: str
    type: Literal["text", "table_cell", "header", "image_caption"] = "text"
    text: str
    reading_order: int
    bbox: Optional[list[float]] = None
    polygon: Optional[list[list[float]]] = None
    source_method: Literal["PDF_NATIVE", "OCR", "EMAIL_TEXT", "EMAIL_HTML", "DOCX_NATIVE"] = "PDF_NATIVE"
    ocr_confidence: Optional[float] = None
    table_id: Optional[str] = None
    row: Optional[int] = None
    col: Optional[int] = None
    rowspan: Optional[int] = None
    colspan: Optional[int] = None
    dom_path: Optional[str] = None
    text_start: Optional[int] = None
    text_end: Optional[int] = None
    section: Optional[Literal["LATEST_BODY", "QUOTED_HISTORY"]] = None
    metadata: dict[str, Any] = Field(default_factory=dict)

    @field_validator("bbox")
    @classmethod
    def validate_bbox(cls, v: Optional[list[float]]) -> Optional[list[float]]:
        if v is None:
            return v
        if len(v) != 4:
            raise ValueError("bbox must contain exactly 4 floats: [x0, y0, x1, y1]")
        for coord in v:
            if coord < 0.0 or coord > 1.0:
                raise ValueError(f"bbox coordinate {coord} out of normalized range [0.0, 1.0]")
        return v


class PageRepresentation(BaseModel):
    page_num: int
    width_points: float
    height_points: float
    rotation: int = 0
    coordinate_system: Literal["NORMALIZED_TOP_LEFT"] = "NORMALIZED_TOP_LEFT"
    source_method: Literal["PDF_NATIVE", "OCR", "HYBRID", "DOCX_NATIVE"] = "PDF_NATIVE"
    quality_metrics: Optional[PageQualityMetrics] = None
    blocks: list[DocumentBlock] = Field(default_factory=list)


class EmailHeaders(BaseModel):
    subject: Optional[str] = None
    from_address: Optional[str] = None
    to_addresses: list[str] = Field(default_factory=list)
    cc_addresses: list[str] = Field(default_factory=list)
    sent_date: Optional[str] = None
    message_id: Optional[str] = None


class EmailRepresentation(BaseModel):
    headers: EmailHeaders = Field(default_factory=EmailHeaders)
    latest_body_text: str = ""
    quoted_history_text: str = ""
    sanitized_html: Optional[str] = None
    blocks: list[DocumentBlock] = Field(default_factory=list)


class AttachmentMetadata(BaseModel):
    ordinal: int
    filename: str
    content_type: str
    size_bytes: int
    sha256: str
    is_supported: bool
    unsupported_reason: Optional[str] = None
    saved_path: Optional[str] = None
    suggested_idempotency_key: Optional[str] = None


class DocumentRepresentation(BaseModel):
    representation_version: str = "1.0"
    doc_id: str
    source_type: Literal["PDF_NATIVE", "PDF_SCANNED", "EMAIL", "EMAIL_ATTACHMENT", "IMAGE", "DOCX"]
    target_schema: str = "SI_V1"
    schema_version: str = "1.0"
    created_at: str = Field(
        default_factory=lambda: datetime.now(timezone.utc).isoformat()
    )
    pages: list[PageRepresentation] = Field(default_factory=list)
    email: Optional[EmailRepresentation] = None
    attachments: list[AttachmentMetadata] = Field(default_factory=list)
    warnings: list[str] = Field(default_factory=list)
    metadata: dict[str, Any] = Field(default_factory=dict)
