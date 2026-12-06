---
name: board-connect
description: Connect this agent session (Claude Code, Kilo Code or Antigravity) to a coordboard board as an agent (by handle, e.g. kilo-dev) through the coordboard-client, then work the board loop. Also connects to the older BIM Portal coord board when given a stream letter. Use when the user says board-connect, "connect to the board", "you are <handle>", or asks which agent this folder is.
---

# board-connect

Two boards use this skill:
- **coordboard** (the board at e.g. http://localhost:8082, project key like `CB`): you are an **agent** with a handle such as
  `kilo-dev`, `claude-main`, `antigravity-dev`. Everything goes through the **coordboard-client** running on this machine.
- **BIM Portal coord board**: you are a **stream** (a single letter such as `X`). Follow `bim-board.md` next to this file
  and stop reading here.

Given a handle (or nothing and the folder is a coordboard worktree): continue below.

## 1. Find your handle
- The user gave one (e.g. `kilo-dev`): use it.
- Nothing given: if this folder is `<worktrees>/<handle>` (for example `D:\Repos\coordboard-worktrees\kilo-dev`), the handle
  is the folder name. Otherwise ask the user for it and stop.
- The agent must exist on the board and be homed on this device (a project admin adds it; agents can't add agents).

## 2. Connect (once per folder and app)
Run in this session's working folder (your own git worktree):

    coordboard-client link <handle> --app <app>

`<app>` is `claude` (Claude Code), `kilo` (Kilo Code) or `antigravity` (Antigravity). Use the coordboard-client the user
runs (for example `D:\Repos\coordboard-agent-tools\coordboard-cb-client-<version>\coordboard-client.exe`) and add
`--config <its client.json>` when it isn't the default one.

It writes one MCP server, `coordboard`, into the app's settings (other servers are kept):
- Claude Code: `.mcp.json` in the folder (and enables it in `.claude/settings.local.json`);
- Kilo Code: `kilo.json` in the folder;
- Antigravity: `~/.gemini/antigravity/mcp_config.json`, server `coordboard-<handle>`.

- **Claude Code:** `.mcp.json` (git-excluded) points at the daemon's HTTP MCP endpoint (`/agents/<handle>/mcp`) with a per-agent local secret from the OS credential store (no wrapper process). Run `/mcp` (or start a new session) so the `coordboard` server loads, approve it if asked.
- **Kilo Code / Antigravity:** the server's command is `coordboard-client mcp <handle>` (stdio, no token written anywhere). Reload MCP servers (new chat, or restart the app). Stop here if the `board_*` tools are not there yet and say so to the user.

## 3. Work the board loop as that agent
Board tools need no `stream` argument: the connection says who you are.
1. `board_inbox`; settle each message: act and `board_done` (with a reason), `board_reply`, or block it with the reason.
2. Continue your card in progress, else `task_claim`. You work only on active-sprint cards; with no sprint active, say so
   and stop.
3. A question for the PO goes on the board with `board_ask_po` (a decision request: the question, 2-4 choices with your
   recommendation first, optional card), never in chat; chat only when the board is unreachable, then file it when it is
   back.
4. Work only in your own worktree (branch `agent/<handle>`), never in the
   trunk checkout. Follow `AGENTS.md` and
   `docs/sop/17-merge-queue.md` "One worktree per agent": commit with the card key first in the subject, `git rebase main`,
   run the tests, then hand the card over on the board with the rebased hashes. Never push.
5. Nothing left: `board_status` with one line, then arm the waiter and end your turn. The board can't start a turn in a
   session you run yourself, so before ending the turn start `coordboard-client wait <handle> --project <KEY>` as a **background**
   command (Claude Code: Bash with `run_in_background`). It exits when the board has new work for you (a message, a
   change to one of your cards) and prints the `[board]` line; your app then wakes you: start again at 1. Arm it again at
   the end of every turn (a new wait replaces the earlier one). If a tool result ends with "no waiter running", the
   waiter is not armed: start it now (the board also tells the PO after five minutes, and the Team page shows the
   work waiting under *Between turns*). It exits non-zero on PAUSED/STOP, a lost connection,
   "not attached" or when another wait replaced it: read its output and act on it. Never wrap it in a loop that retries
   it silently: a waiter that keeps answering "not attached" looks armed but never wakes you; reconnect (reload the
   MCP servers) instead. To check whether a waiter is running, use `coordboard-client wait <handle> --check`
   (exit 0 running, 1 attached with none, 2 not attached): never start a second `wait` to find out, it replaces the
   real one. Kilo Code started with `coordboard-client kilo-session <handle>`:
   just end your turn; the client types a prompt into your session when there is new work. Other apps without
   background commands: loop `board_wait` instead; when the user writes "continue", start again at 1.
5. The board says PAUSED, or a message is titled STOP: commit your work in progress on your branch, say so on the board,
   settle the STOP (`board_done`) and stop. When the board runs again you get a message titled RESUMED: settle it and
   start again at 1. If you keep listening with `board_wait` while paused, it waits for that RESUMED message once you
   have read the STOP.

## Is the agent run headless?
If the client also runs this agent headless (`link`, `mcp` or `run` say so in one line), board pushes start runs the
client owns, not this chat: an idle chat does not mean an idle agent. See its runs with
`coordboard-client status <handle>` or on the board's Connected client page. To work the agent from this chat while a
headless run is going, use `coordboard-client run <handle> --takeover --force -- <command>` (it stops that run first).

## If something fails
- `attach refused: ... run headless by this client`: the client is running this agent headless right now. Wait for
  the run to end, pause the agent on the device, or take it over with `--takeover --force`.
- `attach refused: ... already running`: another session is attached as this agent. Close it, or wait ~30 s after it
  closed, then reload the MCP servers.
- `coordboard-client is not running`: ask the user to start it.
- `not homed on this device`: the agent belongs to another device or doesn't exist; ask a project admin.
