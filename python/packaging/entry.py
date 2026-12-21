"""PyInstaller entry point for the single-file Python client build."""

from __future__ import annotations

import sys

from coordboard_client.cli import main

raise SystemExit(main(sys.argv[1:]))
