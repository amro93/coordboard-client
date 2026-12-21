"""Run the Python client with ``python -m coordboard_client``."""

from __future__ import annotations

import sys

from coordboard_client.cli import main

if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
