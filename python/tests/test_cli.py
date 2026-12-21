from __future__ import annotations

import os
import subprocess
import sys

import pytest

from coordboard_client import __version__
from coordboard_client.cli import HELP_TEXT, TOP_LEVEL_COMMANDS, main
from coordboard_client.version import REVISION_ENV, client_version

EXPECTED_TOP_LEVEL_COMMANDS = {
    "serve",
    "setup",
    "connect",
    "enroll",
    "remove",
    "run",
    "link",
    "mcp",
    "wait",
    "kilo-session",
    "board-context",
    "board-ack",
    "cli",
    "merge-key",
    "acp-check",
    "doctor",
    "status",
    "alerts",
    "update",
    "skills",
    "aliases",
    "help",
}


def test_version_flag_prints_version(capsys: pytest.CaptureFixture[str]) -> None:
    assert main(["--version"]) == 0
    assert capsys.readouterr().out.strip() == client_version()


def test_short_version_flag_prints_version(capsys: pytest.CaptureFixture[str]) -> None:
    assert main(["-v"]) == 0
    assert capsys.readouterr().out.strip() == client_version()


def test_version_starts_with_package_version() -> None:
    assert client_version().startswith(__version__)


def test_version_env_adds_revision(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv(REVISION_ENV, "abc1234")
    assert client_version().endswith("+abc1234")


def test_help_lists_every_top_level_command(capsys: pytest.CaptureFixture[str]) -> None:
    assert main(["--help"]) == 0
    output = capsys.readouterr().out
    assert output == HELP_TEXT
    assert set(TOP_LEVEL_COMMANDS) == EXPECTED_TOP_LEVEL_COMMANDS
    for command in EXPECTED_TOP_LEVEL_COMMANDS:
        assert command in output


def test_help_without_dash_also_prints_help(capsys: pytest.CaptureFixture[str]) -> None:
    assert main(["help"]) == 0
    assert capsys.readouterr().out == HELP_TEXT


def test_known_command_is_an_explicit_stub(capsys: pytest.CaptureFixture[str]) -> None:
    assert main(["doctor"]) == 2
    err = capsys.readouterr().err
    assert "not implemented in the Python skeleton yet" in err
    assert "doctor" in err


def test_unknown_command_is_refused(capsys: pytest.CaptureFixture[str]) -> None:
    assert main(["not-a-command"]) == 2
    assert "Unknown command 'not-a-command'" in capsys.readouterr().err


def test_module_entrypoint_prints_version() -> None:
    result = subprocess.run(
        [sys.executable, "-m", "coordboard_client", "--version"],
        check=True,
        capture_output=True,
        text=True,
        env={**os.environ, REVISION_ENV: ""},
    )
    assert result.stdout.strip().startswith(__version__)
