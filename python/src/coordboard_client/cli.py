"""Command-line entry point for the Python client."""

from __future__ import annotations

import asyncio
import sys
from collections.abc import Sequence

from coordboard_client.connect import connect, remove
from coordboard_client.version import client_version

TOP_LEVEL_COMMANDS: tuple[str, ...] = (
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
)

HELP_TEXT = """\
coordboard (cb, coordboard-client)     run the client (MCP proxy, agent host, local UI on 127.0.0.1:7788)
coordboard-client --version            print the client's version and exit (same as -v and version);
                                       an unknown option prints an error and starts nothing
coordboard-client help                 show this help
coordboard-client aliases [--dir DIR] [--force]
                                       write the coordboard and cb launchers next to the client exe (or in
                                       DIR), never replacing a different file unless --force; says whether
                                       the folder is on PATH
coordboard-client serve --port N       listen on another local port (1024-65535; saved in client.json; also
                                       accepted by connect and setup)
coordboard-client setup [--server URL --project KEY] [--port N] [--app APP --folder DIR --handle NAME] [--yes]
                                       terminal setup wizard: current state, port, server/project with browser
                                       sign-in, CLI detection for all six apps with an optional install,
                                       agent app/folder/handle, launchers, doctor check, summary with the
                                       local page link; --yes takes the defaults without asking
coordboard-client connect --server URL --project KEY [--tenant T] [--name "Office PC"]
                                       set server/project, sign in in the browser (SSO), enrol this device
                                       (a project admin's device is approved at once), then choose the agent
                                       app and the repository folder in the local page that opens
coordboard-client connect --add --server URL --project KEY [--tenant T]
                                       serve one more project from this client (its own device, sign-in,
                                       agents and tokens; run slots and usage pauses are shared per machine)
coordboard-client remove --project KEY stop serving a project added with --add: its keys and agents are
                                       deleted on this machine, the other projects keep running
coordboard-client enroll ...           the same as connect
coordboard-client run <handle> [--takeover [--force]] -- <command> [args]
                                       start an agent by hand with COORDBOARD_AGENT_TOKEN / COORDBOARD_MCP_URL set
coordboard-client link <handle> --app claude|kilo|antigravity|codex|opencode|goose [--folder DIR] [--force]
                                       connect an app you run to the board as that agent (board-connect):
                                       writes its MCP setting to run `coordboard-client mcp <handle>`
                                       and records the folder as the agent's work folder here when it has
                                       none (--force replaces a different one). Run it in the
                                       agent's own worktree: a repository's main checkout is refused
                                       when it has worktrees (--force links it anyway)
coordboard-client mcp <handle>         the stdio MCP server those settings start (attaches through the client)
coordboard-client wait <handle> [--project KEY] [--seconds N | --follow]
                                       wait until the board has new work for an attached agent, print the
                                       [board] line and exit (run it in the background before ending a turn);
                                       --follow stays attached the whole session and prints one line per wake
                                       (run it under a monitor: the agent never shows as gone while it works)
coordboard-client kilo-session <handle> [--port N] [--project KEY] [--kilo PATH]
                                       run an interactive Kilo session (kilo serve + attach here) that the
                                       board wakes with a prompt when there is new work (no board_wait loop)
coordboard-client board-context        read the current card context (for supervised CLIs without MCP)
coordboard-client cli set-path <cli> <path>
                                       set a CLI's executable path after checking it runs --version
coordboard-client cli clear-path <cli>
                                       drop the setting and fall back to PATH/detection
coordboard-client cli install <cli>    install a missing CLI after the PO approves on the board (needs the client running)
coordboard-client cli status           which path each agent CLI uses on this machine
coordboard-client merge-key generate [--project KEY] [--handle NAME]
                                       create the merge push credential in the OS store and print the token once
coordboard-client merge-key set-handle --handle NAME [--project KEY]
                                       use the handle the project admin registered on the board
coordboard-client merge-key enable|disable [--project KEY]
                                       turn the client merge worker on or off (off by default)
coordboard-client merge-key set-workdir --dir DIR [--project KEY]
                                       the project checkout merges run in (default: the first agent folder)
coordboard-client merge-key status [--project KEY]
coordboard-client board-ack --outcome done|blocked --summary "..."
                                       acknowledge the supervised turn (for CLIs without MCP)
coordboard-client acp-check [<handle>] check now whether each agent here (or one) speaks ACP v1 and record it
                                       on the board (MCP-only when not, with the reason)
coordboard-client doctor [--json]      check this device: agents, launchers, bridges, sessions, connection
coordboard-client doctor --fix         also fix what the client owns (its runs, loop counters, re-sync),
                                       each verified; everything else is only reported
coordboard-client doctor --fix --yes   also run the fixes that ask first (stray board servers in
                                       Antigravity's global MCP config; a .bak copy is kept)
coordboard-client doctor restart <handle> [--yes] [--pid N]
                                       stop the agent's app and start it again on the same conversation
                                       (claude --resume / kilo --session), then check it attached; without
                                       --yes it only says what it would do
coordboard-client status [<handle>]    how each agent runs here (headless or attached), its run now and its last runs
coordboard-client alerts [--all] [--json]
                                       the supervisor alerts R1-R10 with their runbook links (exit 1 when one fires)
coordboard-client update               update the running client from the board's build: it checks the
                                       download, stops, starts the new build in a new window with the same
                                       agents on their conversations, and goes back to this build if the
                                       new one does not start (the board shows which)
coordboard-client skills install       install the board-connect skill for Claude Code, Kilo Code, Antigravity
Options: --config <path to client.json> (default: per-user app data folder)
"""


def main(argv: Sequence[str] | None = None) -> int:
    """Run the client CLI."""

    args = list(sys.argv[1:] if argv is None else argv)

    if len(args) == 1 and args[0] in ("--version", "-v", "version"):
        print(client_version())
        return 0

    if not args or args[0].startswith("-"):
        if args and args[0] in ("help", "--help", "-h"):
            print(HELP_TEXT, end="")
            return 0
        command = "serve"
    else:
        command = args[0]

    if command in ("help", "--help", "-h"):
        print(HELP_TEXT, end="")
        return 0

    if command in ("connect", "enroll", "remove"):
        rest = args[1:]
        try:
            return asyncio.run(remove(rest) if command == "remove" else connect(command, rest))
        except KeyboardInterrupt:
            return 130

    if command in TOP_LEVEL_COMMANDS:
        print(
            f"coordboard-client {command}: not implemented in the Python skeleton yet; "
            "the .NET client remains the shipped client until parity (CB-875).",
            file=sys.stderr,
        )
        return 2

    print(f"Unknown command '{command}'. Try coordboard-client help.", file=sys.stderr)
    return 2
