from __future__ import annotations

import hashlib
from pathlib import Path
from typing import Optional

import extract_msg

from document_parser.config import ParserConfig
from document_parser.email_parser import (
    _EmailHtmlParser,
    _parse_address_list,
    _sanitize_filename,
    split_html_inline_quote_items,
    split_plain_text_quote,
)
from document_parser.pdf_parser import FileCorruptedError
from schemas.document_representation import (
    AttachmentMetadata,
    DocumentBlock,
    DocumentRepresentation,
    EmailHeaders,
    EmailRepresentation,
)


def parse_msg_document(
    file_path: str | Path,
    doc_id: str,
    target_schema: str = "SI_V1",
    schema_version: str = "1.0",
    attachments_dir: Optional[str | Path] = None,
    config: Optional[ParserConfig] = None,
) -> DocumentRepresentation:
    """
    Parse an Outlook .msg file into the exact same EmailRepresentation contract as .eml files,
    including reply-history separation, HTML table extraction, and attachment extraction.
    """
    cfg = config or ParserConfig()
    path = Path(file_path)
    if not path.exists() or not path.is_file():
        raise FileCorruptedError(f"MSG file not found: '{path}'")

    raw_bytes = path.read_bytes()
    msg_sha256 = hashlib.sha256(raw_bytes).hexdigest()

    try:
        msg = extract_msg.Message(str(path))
    except Exception as exc:
        raise FileCorruptedError(f"Failed to open MSG file '{path.name}': {exc}") from exc

    warnings: list[str] = []

    def _safe_header_str(attr_name: str) -> Optional[str]:
        try:
            val = getattr(msg, attr_name, None)
            return str(val).strip() if val else None
        except (UnicodeDecodeError, LookupError, ValueError) as exc:
            warnings.append(f"Header '{attr_name}' decode fallback applied: {exc}")
            # Fallback to raw internet header if present
            try:
                hdr_obj = getattr(msg, "header", None)
                if hdr_obj is not None:
                    raw_val = hdr_obj.get(attr_name)
                    if raw_val:
                        return str(raw_val).strip()
            except Exception:
                pass
            return None

    def _safe_address_list(attr_name: str) -> list[str]:
        try:
            raw_val = getattr(msg, attr_name, None)
            return _parse_address_list(raw_val)
        except (UnicodeDecodeError, LookupError, ValueError) as exc:
            warnings.append(f"Header '{attr_name}' address decode fallback applied: {exc}")
            fallback: list[str] = []
            try:
                target_type = 1 if attr_name == "to" else (2 if attr_name == "cc" else None)
                for rec in getattr(msg, "recipients", None) or []:
                    rec_type = getattr(rec, "type", None)
                    if target_type is not None and rec_type is not None:
                        try:
                            if int(rec_type) != target_type:
                                continue
                        except Exception:
                            pass
                    email_addr = getattr(rec, "email", None)
                    name = getattr(rec, "name", None)
                    if name and email_addr and str(name).strip() != str(email_addr).strip():
                        fallback.append(f"{str(name).strip()} <{str(email_addr).strip()}>")
                    elif email_addr:
                        fallback.append(str(email_addr).strip())
                    elif name:
                        fallback.append(str(name).strip())
            except Exception:
                pass
            return fallback

    try:
        subject = _safe_header_str("subject")
        sender = _safe_header_str("sender")
        to_list = _safe_address_list("to")
        cc_list = _safe_address_list("cc")
        sent_date = _safe_header_str("date")
        message_id = _safe_header_str("messageId")

        headers = EmailHeaders(
            subject=subject,
            from_address=sender,
            to_addresses=to_list,
            cc_addresses=cc_list,
            sent_date=sent_date,
            message_id=message_id,
        )

        raw_html = None
        try:
            hb = getattr(msg, "htmlBody", None)
            if hb:
                raw_html = hb.decode("utf-8", errors="replace") if isinstance(hb, (bytes, bytearray)) else str(hb)
        except Exception as exc:
            warnings.append(f"HTML body decode fallback to plain text: {exc}")
            raw_html = None

        raw_plain = ""
        try:
            pb = getattr(msg, "body", None)
            if pb:
                raw_plain = pb.decode("utf-8", errors="replace") if isinstance(pb, (bytes, bytearray)) else str(pb)
        except Exception as exc:
            warnings.append(f"Plain body decode fallback applied: {exc}")
            raw_plain = ""

        attachments: list[AttachmentMetadata] = []

        if attachments_dir:
            att_dir_path = Path(attachments_dir)
            att_dir_path.mkdir(parents=True, exist_ok=True)
        else:
            att_dir_path = None

        parent_key = message_id if message_id else msg_sha256

        for ordinal, att in enumerate(getattr(msg, "attachments", []) or [], start=1):
            filename = (
                getattr(att, "longFilename", None)
                or getattr(att, "shortFilename", None)
                or f"attachment_{ordinal}.bin"
            )
            safe_name = _sanitize_filename(str(filename))
            data = getattr(att, "data", None)
            if not isinstance(data, (bytes, bytearray)):
                continue

            att_bytes = bytes(data)
            att_sha = hashlib.sha256(att_bytes).hexdigest()
            ext = Path(safe_name).suffix.lower()
            is_supported = ext in cfg.supported_attachment_extensions
            saved_path: Optional[str] = None
            unsupported_reason: Optional[str] = None

            if is_supported:
                if att_dir_path is not None:
                    out_file = att_dir_path / f"{ordinal:02d}_{safe_name}"
                    out_file.write_bytes(att_bytes)
                    saved_path = str(out_file)
            else:
                unsupported_reason = f"Attachment extension '{ext or '(none)'}' is not supported."
                warnings.append(f"Skipped unsupported attachment '{safe_name}': {unsupported_reason}")

            attachments.append(
                AttachmentMetadata(
                    ordinal=ordinal,
                    filename=safe_name,
                    content_type=getattr(att, "mimetype", None) or "application/octet-stream",
                    size_bytes=len(att_bytes),
                    sha256=att_sha,
                    is_supported=is_supported,
                    unsupported_reason=unsupported_reason,
                    saved_path=saved_path,
                    suggested_idempotency_key=f"email:{parent_key}:att:{ordinal}:{att_sha[:16]}",
                )
            )
    finally:
        try:
            msg.close()
        except Exception:
            pass

    blocks: list[DocumentBlock] = []
    reading_order = 1
    body_seq = 1
    quote_seq = 1
    sanitized_html: Optional[str] = None
    latest_body_text = ""
    quoted_history_text = ""

    if raw_html and raw_html.strip():
        parser = _EmailHtmlParser()
        parser.feed(raw_html)
        parser.close()
        sanitized_html = "".join(parser.sanitized_parts).strip()

        latest_items, quoted_items = split_html_inline_quote_items(
            parser.latest_items,
            parser.quoted_items,
        )

        latest_lines: list[str] = []
        cursor = 0
        for item in latest_items:
            txt = item["text"]
            start = cursor
            end = start + len(txt)
            cursor = end + 1
            latest_lines.append(txt)

            if item["type"] == "table_cell":
                table_id = f"E_BODY_T{item['table_idx']}"
                block_id = f"{table_id}_R{item['row']}_C{item['col']}"
                blocks.append(
                    DocumentBlock(
                        block_id=block_id,
                        type="table_cell",
                        text=txt,
                        reading_order=reading_order,
                        bbox=None,
                        source_method="EMAIL_HTML",
                        table_id=table_id,
                        row=item["row"],
                        col=item["col"],
                        rowspan=item["rowspan"],
                        colspan=item["colspan"],
                        dom_path=item.get("dom_path"),
                        text_start=start,
                        text_end=end,
                        section="LATEST_BODY",
                    )
                )
            else:
                blocks.append(
                    DocumentBlock(
                        block_id=f"E_BODY_B{body_seq:03d}",
                        type="text",
                        text=txt,
                        reading_order=reading_order,
                        bbox=None,
                        source_method="EMAIL_HTML",
                        dom_path=item.get("dom_path"),
                        text_start=start,
                        text_end=end,
                        section="LATEST_BODY",
                    )
                )
                body_seq += 1
            reading_order += 1

        quoted_lines: list[str] = []
        q_cursor = 0
        for item in quoted_items:
            txt = item["text"]
            start = q_cursor
            end = start + len(txt)
            q_cursor = end + 1
            quoted_lines.append(txt)
            blocks.append(
                DocumentBlock(
                    block_id=f"E_QUOTE_B{quote_seq:03d}",
                    type="text",
                    text=txt,
                    reading_order=reading_order,
                    bbox=None,
                    source_method="EMAIL_HTML",
                    dom_path=item.get("dom_path"),
                    text_start=start,
                    text_end=end,
                    section="QUOTED_HISTORY",
                )
            )
            quote_seq += 1
            reading_order += 1

        latest_body_text = "\n".join(latest_lines)
        quoted_history_text = "\n".join(quoted_lines)

    elif raw_plain.strip():
        latest_body_text, quoted_history_text = split_plain_text_quote(raw_plain)
        cursor = 0
        for line in latest_body_text.splitlines():
            cleaned = line.strip()
            if not cleaned:
                cursor += len(line) + 1
                continue
            start = latest_body_text.find(cleaned, cursor)
            if start < 0:
                start = cursor
            end = start + len(cleaned)
            cursor = end
            blocks.append(
                DocumentBlock(
                    block_id=f"E_BODY_B{body_seq:03d}",
                    type="text",
                    text=cleaned,
                    reading_order=reading_order,
                    bbox=None,
                    source_method="EMAIL_TEXT",
                    text_start=start,
                    text_end=end,
                    section="LATEST_BODY",
                )
            )
            body_seq += 1
            reading_order += 1

        q_cursor = 0
        for line in quoted_history_text.splitlines():
            cleaned = line.strip()
            if not cleaned:
                q_cursor += len(line) + 1
                continue
            start = quoted_history_text.find(cleaned, q_cursor)
            if start < 0:
                start = q_cursor
            end = start + len(cleaned)
            q_cursor = end
            blocks.append(
                DocumentBlock(
                    block_id=f"E_QUOTE_B{quote_seq:03d}",
                    type="text",
                    text=cleaned,
                    reading_order=reading_order,
                    bbox=None,
                    source_method="EMAIL_TEXT",
                    text_start=start,
                    text_end=end,
                    section="QUOTED_HISTORY",
                )
            )
            quote_seq += 1
            reading_order += 1

    email_repr = EmailRepresentation(
        headers=headers,
        latest_body_text=latest_body_text,
        quoted_history_text=quoted_history_text,
        sanitized_html=sanitized_html,
        blocks=blocks,
    )

    return DocumentRepresentation(
        representation_version="1.0",
        doc_id=doc_id,
        source_type="EMAIL",
        target_schema=target_schema,
        schema_version=schema_version,
        pages=[],
        email=email_repr,
        attachments=attachments,
        warnings=warnings,
        metadata={
            "msg_sha256": msg_sha256,
            "has_html": bool(raw_html and raw_html.strip()),
            "has_plain": bool(raw_plain.strip()),
            "attachment_count": len(attachments),
        },
    )
