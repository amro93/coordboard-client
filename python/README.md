# coordboard-client (Python)

This directory holds the Python port of `coordboard-client` (CB-872). Today `connect`, `enroll`, `remove`, `--version` and
`--help` work (CB-875, CB-877); every other top-level command is reserved for the stories that follow.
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

## Connect this computer to a board

```bash
uv run coordboard-client connect --server https://board.example.com --project KEY
```

It prints an address and a short code. Approve the code in any browser, on any device; the computer is then enrolled and
the agent the board created is linked to it. The board must offer device sign-in (CB-2137). The command ends after the
enrolment: serving agents comes with CB-879 and CB-882.

It shares the .NET client's state, so either client can continue what the other started:

- **`client.json`**: same place (or `COORDBOARD_CLIENT_CONFIG`, or `--config`) and same content. Settings this client does
  not know are kept when it saves. A file that is not valid JSON is never overwritten.
- **Secrets**: the OS credential store only (Windows Credential Manager with DPAPI, the macOS login keychain, or the
  Linux Secret Service through `secret-tool`). There is no file fallback: without a usable store the client says what is
  missing and stops.

Connecting again keeps the enrolled device. A device whose key is gone, or that the board revoked or rejected, is enrolled
again with a new key.

`cryptography` is a direct dependency for the device's P-256 key; the standard library has no ECDSA. It was already
installed through `mcp`.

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
| `config.py`, `secrets.py` | `client.json` and the OS credential store |
| `device_keys.py`, `auth.py`, `board.py` | the device key, the person's sign-in, the board's HTTP API |
| `enrolment.py`, `connect.py` | the device and its project; the `connect`, `enroll` and `remove` commands |
| `packaging/entry.py` | PyInstaller entry script |
| `tests` | pytest suite |
| `pyproject.toml` / `uv.lock` | project metadata, dependencies and locked versions |
