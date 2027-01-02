from __future__ import annotations

import hashlib
import html
import re
from email import policy
from email.parser import BytesParser
from html.parser import HTMLParser
from pathlib import Path
from typing import Optional

from document_parser.config import ParserConfig
from document_parser.pdf_parser import FileCorruptedError
from schemas.document_representation import (
    AttachmentMetadata,
    DocumentBlock,
    DocumentRepresentation,
    EmailHeaders,
    EmailRepresentation,
)

# Common reply / forward quote boundary markers
QUOTE_SPLIT_PATTERNS = [
    re.compile(r"^\s*-{3,}\s*Original Message\s*-{3,}\s*$", re.IGNORECASE | re.MULTILINE),
    re.compile(r"^\s*-{3,}\s*Forwarded message\s*-{3,}\s*$", re.IGNORECASE | re.MULTILINE),
    re.compile(r"^\s*On .+ wrote:\s*$", re.IGNORECASE | re.MULTILINE),
    re.compile(r"^\s*(?:From|寄件者|發件人|发件人)\s*[:：]\s*.+\r?\n\s*(?:Sent|Date|傳送時間|寄件日期|發送時間|发送时间)\s*[:：]\s*.+", re.IGNORECASE | re.MULTILINE),
]

HTML_ORIG_BOUNDARY_RE = re.compile(
    r"^\s*-{3,}\s*(?:Original Message|Forwarded message)\s*-{3,}\s*$",
    re.IGNORECASE,
)
HTML_FROM_HEADER_RE = re.compile(r"^\s*(?:From|寄件者|發件人|发件人)\s*[:：]", re.IGNORECASE)
HTML_SENT_HEADER_RE = re.compile(r"^\s*(?:Sent|Date|傳送時間|寄件日期|發送時間|发送时间)\s*[:：]", re.IGNORECASE)
HTML_STRUCTURED_FIELD_RE = re.compile(r"^\s*(?:\d{1,2}\s*[:.)]\s*\S|.{2,40}\s*[:：]\s*\S)")


def split_html_inline_quote_items(
    latest_items: list[dict],
    quoted_items: list[dict],
) -> tuple[list[dict], list[dict]]:
    """
    Detect Outlook / enterprise HTML reply & forward thread boundaries that are not wrapped
    in <blockquote> or <div id="divRplyFwdMsg"> (e.g., plain <p>From: ... <p>Sent: ... or
    -----Original Message-----).

    Cover-note aware: if the top section before the first boundary is only a brief forwarding
    cover note (no table cells and fewer than 3 structured key:value lines and < 12 items),
    preserve the first forwarded message in LATEST_BODY and split at the next history boundary.
    """
    if not latest_items:
        return latest_items, quoted_items

    boundaries: list[int] = []
    n = len(latest_items)
    for i, item in enumerate(latest_items):
        if item.get("type") == "table_cell":
            continue
        txt = (item.get("text") or "").strip()
        if not txt:
            continue
        if HTML_ORIG_BOUNDARY_RE.match(txt):
            boundaries.append(i)
            continue
        if HTML_FROM_HEADER_RE.match(txt):
            # Look ahead within next 4 non-empty text items for Sent/Date header
            lookahead = [
                (latest_items[j].get("text") or "").strip()
                for j in range(i + 1, min(i + 5, n))
                if latest_items[j].get("type") != "table_cell"
            ]
            if any(HTML_SENT_HEADER_RE.match(t) for t in lookahead):
                # Avoid duplicate boundary right after -----Original Message-----
                if not boundaries or i - boundaries[-1] > 2:
                    boundaries.append(i)

    if not boundaries:
        return latest_items, quoted_items

    def _has_substantive_content(items_slice: list[dict]) -> bool:
        if any(it.get("type") == "table_cell" for it in items_slice):
            return True
        if len(items_slice) >= 12:
            return True
        kv_hits = sum(
            1 for it in items_slice
            if HTML_STRUCTURED_FIELD_RE.match((it.get("text") or "").strip())
            and not HTML_FROM_HEADER_RE.match((it.get("text") or "").strip())
            and not HTML_SENT_HEADER_RE.match((it.get("text") or "").strip())
        )
        return kv_hits >= 3

    split_idx: Optional[int] = None
    for b_idx in boundaries:
        if _has_substantive_content(latest_items[:b_idx]):
            split_idx = b_idx
            break

    if split_idx is None:
        return latest_items, quoted_items

    kept_latest = latest_items[:split_idx]
    moved_quoted = [
        {**it, "section": "QUOTED_HISTORY"}
        for it in latest_items[split_idx:]
    ]
    return kept_latest, moved_quoted + quoted_items

STRIP_CONTENT_TAGS = {"script", "style", "iframe", "object", "embed", "noscript", "head"}
ALLOWED_SANITIZED_TAGS = {
    "p", "br", "div", "span", "strong", "b", "em", "i", "u",
    "ul", "ol", "li", "table", "thead", "tbody", "tfoot", "tr", "th", "td",
    "blockquote", "pre", "code", "h1", "h2", "h3", "h4", "h5", "h6", "hr", "a",
}
SAFE_ATTRS = {"colspan", "rowspan", "href", "title"}


def _sanitize_filename(filename: str) -> str:
    cleaned = re.sub(r'[<>:"/\\|?*\x00-\x1f]', "_", filename).strip()
    return cleaned or "attachment.bin"


def _parse_address_list(header_val: Optional[str]) -> list[str]:
    if not header_val:
        return []
    return [part.strip() for part in str(header_val).split(",") if part.strip()]


def split_plain_text_quote(text: str) -> tuple[str, str]:
    """
    Separate latest body from quoted/forwarded history in plain text without
    permanently deleting historical content.
    """
    if not text:
        return "", ""

    earliest_idx: Optional[int] = None
    for pattern in QUOTE_SPLIT_PATTERNS:
        m = pattern.search(text)
        if m:
            if earliest_idx is None or m.start() < earliest_idx:
                earliest_idx = m.start()

    # Also check leading '>' quoted lines block if no explicit header boundary matched
    if earliest_idx is None:
        lines = text.splitlines(keepends=True)
        offset = 0
        for line in lines:
            if line.lstrip().startswith(">"):
                earliest_idx = offset
                break
            offset += len(line)

    if earliest_idx is None:
        return text.strip(), ""

    latest = text[:earliest_idx].strip()
    quoted = text[earliest_idx:].strip()
    return latest, quoted


class _EmailHtmlParser(HTMLParser):
    """
    Safe HTML parser that simultaneously:
    1. Produces sanitized HTML (removing scripts, styles, tracking pixels, on* handlers).
    2. Extracts structured text blocks and HTML tables with row/col/rowspan/colspan.
    3. Distinguishes LATEST_BODY vs QUOTED_HISTORY (e.g. <blockquote>, class="gmail_quote").
    """

    def __init__(self) -> None:
        super().__init__(convert_charrefs=True)
        self._skip_depth = 0
        self._quote_depth = 0
        self._quote_tag_stack: list[bool] = []
        self._tag_stack: list[str] = []

        self.sanitized_parts: list[str] = []

        # Block & table extraction state
        self._current_text_buf: list[str] = []
        self._in_table = False
        self._table_counter = 0
        self._current_table_idx = 0
        self._current_row = 0
        self._current_col = 0
        self._in_cell = False
        self._cell_buf: list[str] = []
        self._cell_rowspan = 1
        self._cell_colspan = 1
        self._cell_dom_path = ""
        self._occupied: dict[tuple[int, int], bool] = {}

        self.latest_items: list[dict] = []
        self.quoted_items: list[dict] = []

    def _dom_path(self) -> str:
        return "/" + "/".join(self._tag_stack) if self._tag_stack else "/"

    def _is_tracking_pixel(self, tag: str, attrs_dict: dict[str, str]) -> bool:
        if tag != "img":
            return False
        w = (attrs_dict.get("width") or "").strip().lower().replace("px", "")
        h = (attrs_dict.get("height") or "").strip().lower().replace("px", "")
        if w in {"0", "1"} or h in {"0", "1"}:
            return True
        style = (attrs_dict.get("style") or "").lower()
        if "display:none" in style.replace(" ", "") or "visibility:hidden" in style.replace(" ", ""):
            return True
        return False

    def _flush_text(self) -> None:
        if not self._current_text_buf:
            return
        raw = "".join(self._current_text_buf)
        self._current_text_buf.clear()
        for line in raw.splitlines():
            cleaned = " ".join(line.split()).strip()
            if not cleaned:
                continue
            target = self.quoted_items if self._quote_depth > 0 else self.latest_items
            target.append(
                {
                    "type": "text",
                    "text": cleaned,
                    "dom_path": self._dom_path(),
                    "section": "QUOTED_HISTORY" if self._quote_depth > 0 else "LATEST_BODY",
                }
            )

    def handle_starttag(self, tag: str, attrs: list[tuple[str, Optional[str]]]) -> None:
        tag_l = tag.lower()
        attrs_dict = {k.lower(): (v or "") for k, v in attrs}

        if tag_l in STRIP_CONTENT_TAGS:
            self._skip_depth += 1
            return

        if self._skip_depth > 0:
            return

        if self._is_tracking_pixel(tag_l, attrs_dict):
            return

        # Detect quote containers
        css_class = attrs_dict.get("class", "").lower()
        elem_id = attrs_dict.get("id", "").lower()
        is_quote = (
            tag_l == "blockquote"
            or "gmail_quote" in css_class
            or "yahoo_quoted" in css_class
            or "outlookmessageheader" in css_class
            or elem_id in {"divrplyfwdmsg", "appendonsend"}
        )

        if tag_l in {"p", "div", "br", "tr", "li", "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "table"}:
            if not self._in_cell:
                self._flush_text()

        self._tag_stack.append(tag_l)
        self._quote_tag_stack.append(is_quote)
        if is_quote:
            self._quote_depth += 1

        # Build sanitized HTML tag
        if tag_l in ALLOWED_SANITIZED_TAGS:
            safe_attr_parts: list[str] = []
            for k, v in attrs_dict.items():
                if k.startswith("on"):
                    continue
                if k not in SAFE_ATTRS:
                    continue
                if k == "href" and v.strip().lower().startswith("javascript:"):
                    continue
                safe_attr_parts.append(f'{k}="{html.escape(v, quote=True)}"')
            attr_str = (" " + " ".join(safe_attr_parts)) if safe_attr_parts else ""
            self.sanitized_parts.append(f"<{tag_l}{attr_str}>")

        # Table handling
        if tag_l == "table":
            self._in_table = True
            self._table_counter += 1
            self._current_table_idx = self._table_counter
            self._current_row = 0
            self._occupied.clear()
        elif tag_l == "tr" and self._in_table:
            self._current_row += 1
            self._current_col = 0
        elif tag_l in {"td", "th"} and self._in_table:
            self._in_cell = True
            self._cell_buf.clear()
            self._current_col += 1
            while self._occupied.get((self._current_row, self._current_col)):
                self._current_col += 1
            try:
                self._cell_rowspan = max(1, int(attrs_dict.get("rowspan") or "1"))
            except ValueError:
                self._cell_rowspan = 1
            try:
                self._cell_colspan = max(1, int(attrs_dict.get("colspan") or "1"))
            except ValueError:
                self._cell_colspan = 1
            for dr in range(self._cell_rowspan):
                for dc in range(self._cell_colspan):
                    self._occupied[(self._current_row + dr, self._current_col + dc)] = True
            self._cell_dom_path = self._dom_path()

    def handle_endtag(self, tag: str) -> None:
        tag_l = tag.lower()
        if tag_l in STRIP_CONTENT_TAGS:
            if self._skip_depth > 0:
                self._skip_depth -= 1
            return

        if self._skip_depth > 0:
            return

        if tag_l in {"td", "th"} and self._in_cell:
            cell_text = " ".join("".join(self._cell_buf).split()).strip()
            self._cell_buf.clear()
            self._in_cell = False
            if cell_text:
                section = "QUOTED_HISTORY" if self._quote_depth > 0 else "LATEST_BODY"
                target = self.quoted_items if self._quote_depth > 0 else self.latest_items
                target.append(
                    {
                        "type": "table_cell",
                        "text": cell_text,
                        "table_idx": self._current_table_idx,
                        "row": self._current_row,
                        "col": self._current_col,
                        "rowspan": self._cell_rowspan,
                        "colspan": self._cell_colspan,
                        "dom_path": self._cell_dom_path,
                        "section": section,
                    }
                )
        elif tag_l == "table" and self._in_table:
            self._in_table = False
            self._occupied.clear()
        elif tag_l in {"p", "div", "li", "h1", "h2", "h3", "h4", "h5", "h6", "blockquote"}:
            if not self._in_cell:
                self._flush_text()

        if tag_l in ALLOWED_SANITIZED_TAGS and tag_l not in {"br", "hr"}:
            self.sanitized_parts.append(f"</{tag_l}>")

        if self._tag_stack:
            self._tag_stack.pop()
        if self._quote_tag_stack:
            was_quote = self._quote_tag_stack.pop()
            if was_quote and self._quote_depth > 0:
                self._quote_depth -= 1

    def handle_data(self, data: str) -> None:
        if self._skip_depth > 0:
            return
        if data:
            self.sanitized_parts.append(html.escape(data))
        if self._in_cell:
            self._cell_buf.append(data)
        else:
            self._current_text_buf.append(data)

    def close(self) -> None:
        self._flush_text()
        super().close()


def parse_eml_document(
    file_path: str | Path,
    doc_id: str,
    target_schema: str = "SI_V1",
    schema_version: str = "1.0",
    attachments_dir: Optional[str | Path] = None,
    config: Optional[ParserConfig] = None,
) -> DocumentRepresentation:
    cfg = config or ParserConfig()
    path = Path(file_path)

    try:
        raw_bytes = path.read_bytes()
        eml_sha256 = hashlib.sha256(raw_bytes).hexdigest()
        msg = BytesParser(policy=policy.default).parsebytes(raw_bytes)
    except Exception as exc:
        raise FileCorruptedError(f"Failed to parse EML file '{path.name}': {exc}") from exc

    if not msg.keys():
        raise FileCorruptedError(f"File '{path.name}' does not appear to be a valid RFC822 EML message.")

    message_id_raw = msg.get("Message-ID")
    message_id = str(message_id_raw).strip() if message_id_raw else None
    msg_id_key = message_id.strip("<>") if message_id else eml_sha256

    headers = EmailHeaders(
        subject=str(msg.get("Subject")).strip() if msg.get("Subject") else None,
        from_address=str(msg.get("From")).strip() if msg.get("From") else None,
        to_addresses=_parse_address_list(msg.get("To")),
        cc_addresses=_parse_address_list(msg.get("Cc")),
        sent_date=str(msg.get("Date")).strip() if msg.get("Date") else None,
        message_id=message_id,
    )

    plain_parts: list[str] = []
    html_parts: list[str] = []
    attachments: list[AttachmentMetadata] = []
    warnings: list[str] = []
    att_ordinal = 0

    att_dir_path: Optional[Path] = None
    if attachments_dir is not None:
        att_dir_path = Path(attachments_dir)
        att_dir_path.mkdir(parents=True, exist_ok=True)

    for part in msg.walk():
        if part.is_multipart():
            continue

        content_disp = (part.get_content_disposition() or "").lower()
        content_type = (part.get_content_type() or "application/octet-stream").lower()
        filename = part.get_filename()

        is_attachment = content_disp == "attachment" or (
            filename is not None and content_type not in {"text/plain", "text/html"}
        )

        if is_attachment:
            att_ordinal += 1
            payload = part.get_payload(decode=True) or b""
            att_sha = hashlib.sha256(payload).hexdigest()
            orig_name = filename or f"attachment_{att_ordinal}.bin"
            safe_name = _sanitize_filename(orig_name)
            ext = Path(safe_name).suffix.lower()

            is_supported = ext in cfg.supported_attachment_extensions
            saved_path_str: Optional[str] = None
            unsupported_reason: Optional[str] = None

            if is_supported:
                if att_dir_path is not None:
                    out_file = att_dir_path / f"{att_ordinal:02d}_{att_sha[:12]}_{safe_name}"
                    out_file.write_bytes(payload)
                    saved_path_str = str(out_file)
            else:
                unsupported_reason = f"UNSUPPORTED_ATTACHMENT_TYPE:{ext or content_type}"
                warnings.append(
                    f"Attachment '{orig_name}' ({content_type}) is not supported for automatic parsing."
                )

            attachments.append(
                AttachmentMetadata(
                    ordinal=att_ordinal,
                    filename=orig_name,
                    content_type=content_type,
                    size_bytes=len(payload),
                    sha256=att_sha,
                    is_supported=is_supported,
                    unsupported_reason=unsupported_reason,
                    saved_path=saved_path_str,
                    suggested_idempotency_key=f"email:{msg_id_key}:attachment:{att_ordinal}:{att_sha}",
                )
            )
            continue

        # Body content
        if content_type == "text/html":
            try:
                html_parts.append(part.get_content())
            except Exception:
                payload = part.get_payload(decode=True) or b""
                html_parts.append(payload.decode("utf-8", errors="replace"))
        elif content_type == "text/plain":
            try:
                plain_parts.append(part.get_content())
            except Exception:
                payload = part.get_payload(decode=True) or b""
                plain_parts.append(payload.decode("utf-8", errors="replace"))

    blocks: list[DocumentBlock] = []
    sanitized_html: Optional[str] = None
    latest_body_text = ""
    quoted_history_text = ""

    reading_order = 1
    body_seq = 1
    quote_seq = 1

    if html_parts:
        raw_html = "\n".join(html_parts)
        hp = _EmailHtmlParser()
        hp.feed(raw_html)
        hp.close()
        sanitized_html = "".join(hp.sanitized_parts)

        # Separate inline Outlook/forward thread markers while keeping cover-note forwards intact
        final_latest, final_quoted = split_html_inline_quote_items(
            hp.latest_items,
            hp.quoted_items,
        )

        latest_lines_acc: list[str] = []
        cursor = 0
        for item in final_latest:
            txt = item["text"]
            start = cursor
            end = start + len(txt)
            cursor = end + 1
            latest_lines_acc.append(txt)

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
                        dom_path=item["dom_path"],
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
                        dom_path=item["dom_path"],
                        text_start=start,
                        text_end=end,
                        section="LATEST_BODY",
                    )
                )
                body_seq += 1
            reading_order += 1

        quoted_lines_acc: list[str] = []
        q_cursor = 0
        for item in final_quoted:
            txt = item["text"]
            start = q_cursor
            end = start + len(txt)
            q_cursor = end + 1
            quoted_lines_acc.append(txt)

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

        latest_body_text = "\n".join(latest_lines_acc)
        quoted_history_text = "\n".join(quoted_lines_acc)

    elif plain_parts:
        raw_plain = "\n".join(plain_parts)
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
            "eml_sha256": eml_sha256,
            "has_html": bool(html_parts),
            "has_plain": bool(plain_parts),
            "attachment_count": len(attachments),
        },
    )
