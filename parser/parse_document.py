#!/usr/bin/env python3
"""Entry point for Document Extraction V1 Python Document Parser CLI."""

from __future__ import annotations

import os
import sys
from pathlib import Path

# Prevent PaddleX from probing remote model hosters during startup
os.environ.setdefault("PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK", "True")
os.environ.setdefault("DISABLE_MODEL_SOURCE_CHECK", "True")

PARSER_ROOT = Path(__file__).resolve().parent
if str(PARSER_ROOT) not in sys.path:
    sys.path.insert(0, str(PARSER_ROOT))

from document_parser.cli import main  # noqa: E402

if __name__ == "__main__":
    sys.exit(main())
