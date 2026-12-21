"""Version printing for ``coordboard-client --version``."""

from __future__ import annotations

import importlib.metadata
import os

from coordboard_client._version import __version__

PACKAGE_NAME = "coordboard-client"
REVISION_ENV = "COORDBOARD_CLIENT_REVISION"


def client_version() -> str:
    """Return the package version, with an optional short build revision.

    The .NET client prints ``<version>+<short sha>``. CI can set
    ``COORDBOARD_CLIENT_REVISION`` when building a binary so the same shape is
    available before the updater and build feed exist.
    """

    try:
        base = importlib.metadata.version(PACKAGE_NAME)
    except importlib.metadata.PackageNotFoundError:
        base = __version__
    revision = os.environ.get(REVISION_ENV, "").strip()
    return f"{base}+{revision}" if revision else base
