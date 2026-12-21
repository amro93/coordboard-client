# coordboard-client (Python)

This directory holds the Python port of `coordboard-client` (CB-872). It is a **skeleton** today (CB-875):
`coordboard-client --version` and `--help` work, and every top-level command is reserved for the stories that follow.
The .NET client in `src/Client/Coordboard.Client` remains the shipped client until the parity suite is green and the
cut-over happens (CB-888).

The stack decision is [ADR 0005](../../docs/dev/adr/0005-python-client.md) in the coordboard repository.

## Requirements

Only [uv](https://docs.astral.sh/uv/) is needed for development; uv fetches Python 3.12 when it is missing. There is
no .NET SDK and no system Python package to install.

## Run from source

```bash
cd python
uv sync
uv run coordboard-client --version
uv run coordboard-client --help
```

## Pull and run in one command (no .NET SDK)

The wheel built from this directory is the package the future `uvx coordboard-client` entry point installs:

```bash
uv build
uvx --python 3.12 --from dist/coordboard_client-*.whl coordboard-client --version
```

## Checks

```bash
uv sync --frozen --python 3.12
uv run ruff check .
uv run ruff format --check .
uv run mypy
uv run pytest
```

## Single-file binary

CI builds a PyInstaller one-file executable on Windows, macOS and Linux and runs `--version` on each
(`.github/workflows/python.yml`). Locally:

```bash
uv run pyinstaller --noconfirm --clean --onefile --name coordboard-client --paths src packaging/entry.py
dist/coordboard-client --version
```

## Layout

| Path | |
|---|---|
| `src/coordboard_client` | the Python package (`coordboard-client` console script) |
| `packaging/entry.py` | PyInstaller entry script |
| `tests` | pytest suite |
| `pyproject.toml` / `uv.lock` | project metadata, dependencies and locked versions |
