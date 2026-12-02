from __future__ import annotations

import unicodedata
from schemas.document_representation import PageQualityMetrics
from document_parser.config import QualityThresholds


def evaluate_native_text_quality(
    raw_text: str,
    block_count: int,
    image_coverage_ratio: float,
    thresholds: QualityThresholds,
) -> PageQualityMetrics:
    """
    Evaluate whether native PDF text layer is reliable or should trigger OCR fallback.
    Per spec 4.2.1: do not rely solely on U+FFFD; evaluate valid char count,
    printable ratio, replacement char ratio, abnormal control chars, and image coverage.
    """
    total_chars = len(raw_text)
    if total_chars == 0:
        return PageQualityMetrics(
            char_count=0,
            valid_char_count=0,
            printable_ratio=0.0,
            replacement_char_ratio=0.0,
            control_char_ratio=0.0,
            block_count=block_count,
            image_coverage_ratio=round(image_coverage_ratio, 4),
            is_acceptable=False,
            fallback_reasons=["NO_NATIVE_TEXT"],
        )

    non_ws_chars = [ch for ch in raw_text if not ch.isspace()]
    non_ws_count = len(non_ws_chars)

    replacement_count = sum(1 for ch in raw_text if ch == "\ufffd")
    control_count = 0
    printable_count = 0
    valid_count = 0

    for ch in non_ws_chars:
        cat = unicodedata.category(ch)
        if ch == "\ufffd":
            continue
        if cat.startswith("C"):
            control_count += 1
        else:
            printable_count += 1
            if ch.isalnum() or cat.startswith(("L", "N", "P", "S")):
                valid_count += 1

    denom = max(non_ws_count, 1)
    printable_ratio = printable_count / denom
    replacement_ratio = replacement_count / denom
    control_ratio = control_count / denom

    reasons: list[str] = []
    if valid_count < thresholds.min_valid_chars_per_page:
        reasons.append(f"LOW_VALID_CHAR_COUNT:{valid_count}")
    if printable_ratio < thresholds.min_printable_ratio:
        reasons.append(f"LOW_PRINTABLE_RATIO:{printable_ratio:.3f}")
    if replacement_ratio > thresholds.max_replacement_char_ratio:
        reasons.append(f"HIGH_REPLACEMENT_CHAR_RATIO:{replacement_ratio:.3f}")
    if control_ratio > thresholds.max_control_char_ratio:
        reasons.append(f"HIGH_CONTROL_CHAR_RATIO:{control_ratio:.3f}")
    if (
        image_coverage_ratio >= thresholds.max_image_coverage_without_text
        and valid_count < thresholds.min_chars_for_high_image_page
    ):
        reasons.append(f"IMAGE_DOMINATED_PAGE:{image_coverage_ratio:.3f}")

    return PageQualityMetrics(
        char_count=total_chars,
        valid_char_count=valid_count,
        printable_ratio=round(printable_ratio, 4),
        replacement_char_ratio=round(replacement_ratio, 4),
        control_char_ratio=round(control_ratio, 4),
        block_count=block_count,
        image_coverage_ratio=round(image_coverage_ratio, 4),
        is_acceptable=len(reasons) == 0,
        fallback_reasons=reasons,
    )
