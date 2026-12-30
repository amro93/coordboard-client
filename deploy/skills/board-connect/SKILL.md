---
name: board-connect
description: Connect this agent session (Claude Code, Kilo Code, Antigravity, Codex, OpenCode or Goose) to a coordboard board as an agent (by handle, e.g. kilo-dev) through the coordboard-client, then work the board loop. Use when the user says board-connect, "connect to the board", "you are <handle>", or asks which agent this folder is.
---

# board-connect

On a **coordboard** board (e.g. http://localhost:8082, project key like `CB`) you are an **agent** with a handle such as
`kilo-dev`, `claude-main`, `antigravity-dev`. Everything goes through the **coordboard-client** running on this machine
(`coordboard` and `cb` are the short launchers for the same command; the examples work with any of them).

## 1. Find your handle
- The user gave one (e.g. `kilo-dev`): use it.
- Nothing given: if this folder is `<worktrees>/<handle>` (for example `<worktrees>\kilo-dev`), the handle
  is the folder name. Otherwise ask the user for it and stop.
- The agent must exist on the board and be homed on this device (a project admin adds it; agents can't add agents).

## 2. Connect (once per folder and app)
Run in this session's working folder, which must be your own git worktree, **never the trunk** (the repository's main
checkout):

    coordboard-client link <handle> --app <app>

A link in the trunk makes every session opened there attach as you and take you over (CB-1304), so for Claude Code and
Kilo Code `link` refuses a main checkout whose repository has worktrees (`... is the main checkout of <repo>, not an
agent's worktree ...`). Go to your own worktree and run it there; don't pass `--force` unless the user asks. One link per
agent, in its own worktree.

`<app>` is `claude` (Claude Code), `kilo` (Kilo Code), `antigravity` (Antigravity), `codex` (Codex CLI), `opencode`
(OpenCode) or `goose` (Goose). Use the
coordboard-client the user runs (for example `<tools folder>\coordboard-client.exe`) and add
`--config <its client.json>` when it isn't the default one.

It writes one MCP server, `coordboard`, into the app's settings (other servers are kept):
- Claude Code: `.mcp.json` in the folder (and enables it in `.claude/settings.local.json`);
- Kilo Code: `kilo.json` in the folder;
- Antigravity: `~/.gemini/antigravity/mcp_config.json`, server `coordboard-<handle>`;
- Codex CLI: `~/.codex/config.toml`, server `coordboard-<handle>` (Codex 0.179 ignores a project `.codex/config.toml`
  unless the project is trusted, so link writes the user-level file). Headless Codex cannot route tool permissions
  through the board: it uses its sandbox and `-a never` only;
- OpenCode: `opencode.json` in the folder (a local server under `mcp.servers.coordboard`, and an allow permission for
  `coordboard_*`; a headless OpenCode run uses ACP `opencode acp` by default, which receives the board's server too);
- Goose: its settings are YAML in `~/.config/goose/config.yaml` and `goose configure` is interactive, so `link --app goose`
  refuses and prints the exact manual step (add a stdio extension `coordboard` with `<exe> mcp <handle>`). A headless
  Goose run uses ACP (`goose acp`) by default, which receives the board's MCP server from the client.

- **Every app** (Claude Code too, since CB-905): the server's command is `coordboard-client mcp <handle>` (stdio, no token
  written anywhere; `.mcp.json` is git-excluded). Claude Code: run `/mcp` (or start a new session) so the `coordboard`
  server loads, approve it if asked. Kilo Code / Antigravity: reload MCP servers (new chat, or restart the app). Stop here
  if the `board_*` tools are not there yet and say so to the user.

## 3. Work the board loop as that agent
Board tools need no `stream` argument: the connection says who you are.
1. `board_inbox`; settle each message: act and `board_done` (with a reason), `board_reply`, or block it with the reason.
2. Continue your card in progress, else `task_claim`. You work only on active-sprint cards; with no sprint active, say so
   and stop. **Backlog cards are not built until planned:** never start, implement or push work for a card in Backlog
   (or outside the active sprint) because you can see it or it is assigned to you. Refine it or ask the PM; wait until
   `task_claim` gives it to you in a sprint.
3. A question for the PO goes on the board with `board_ask_po` (a decision request: the question, 2-4 choices with your
   recommendation first, optional card), never in chat; chat only when the board is unreachable, then file it when it is
   back.
4. Work only in your own worktree (branch `agent/<handle>`), never in the
   trunk checkout. Follow `AGENTS.md` and
   `docs/sop/17-merge-queue.md` "One worktree per agent": commit with the card key first in the subject, `git rebase main`,
   run the tests, then push your own card branch (`git push origin agent/<handle>-<card>`; your own `agent/<handle>-*`
   branches only, never main, never another agent's, never force: when a rebased push is refused, push under a new name
   such as `-r2`). Check it is there: `git ls-remote origin agent/<handle>-<card>` must show the commit you hand over.
   Then hand the card over on the board with that hash and branch (CB-1262, CB-1598).
5. Keep your waiter attached the whole session, also while you build: a waiter that drops during a long build or test
   run makes the board count you as gone and hand your card to another agent (CB-978, CB-1003).
   - **Claude Code with the Monitor tool:** right after connecting, run
     `coordboard-client wait <handle> --project <KEY> --follow` under **Monitor** with `timeout_ms` 1800000. It never
     exits on work: it prints one `[board]` line per wake and waits again at once, and each line wakes you. A Monitor
     expires after at most 30 minutes and tells you once: start the follow waiter again under Monitor on each expiry
     notice, or you go deaf. Never run `--follow` as a plain background command (Bash `run_in_background`): its lines
     do not wake you, only an exit does.
   - **Claude Code without Monitor, or a client that refuses `--follow`** (older than sprint 13): start the one-shot
     `coordboard-client wait <handle> --project <KEY>` as a background command (Bash `run_in_background`) before ending
     each turn, and again before any long build or test run. It exits with the `[board]` line when the board has work
     for you, and the exit wakes you.
   - **Claude Code, while a build or test runs in the background:** end your turn. The command goes on, the app wakes you
     when it is done, and messages reach you meanwhile. Don't keep the turn open only to wait (CB-3484).
   - **Kilo Code started with `coordboard-client kilo-session <handle>`:** just end your turn; the client types a prompt
     into your session when there is new work. Other apps without background commands: loop `board_wait` instead; when
     the user writes "continue", start again at 1.

   Nothing left: `board_status` with one line and end your turn with the waiter armed; when it wakes you, start again
   at 1. A waiter exits non-zero on PAUSED/STOP (see step 6), a newer `wait`, or a connection it cannot get back: read
   its output and act on it. If a tool result ends with "no waiter running", the waiter is not armed: start it now (the
   board also tells the PO after five minutes, and the Team page shows the work waiting under *Between turns*). To
   check whether a waiter is running, use `coordboard-client wait <handle> --check` (exit 0 running, 1 attached with
   none, 2 not attached, 3 it could not find out): never start a second `wait` to find out, it replaces the real one. Never wrap a `wait` in a
   loop that retries it silently: a waiter that keeps answering "not attached" looks armed but never wakes you;
   reconnect (reload the MCP servers) instead.
6. The board says PAUSED, or a message is titled STOP: commit your work in progress on your branch, say so on the board,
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
- `attach refused: ... is attached by another session (<app> pid ..., mcp pid ..., cwd ..., since HH:mm)`: another
  session is attached as this agent; the message names it (and your own worktree). Close it, or wait ~30 s after it
  closed, then reload the MCP servers. A `cwd` in the trunk means a session there took you over: close it and never link
  the trunk.
- `<handle> works in <workDir> on this device; this session runs in the main checkout <cwd>` (wrong folder): this session
  was opened in the trunk, not your worktree. It is not retried: open the session in `<workDir>` instead.
- `link` says `... is the main checkout of <repo>, not an agent's worktree`: run it in your own worktree (step 2).
- `coordboard-client is not running`: ask the user to start it.
- `not homed on this device`: the agent belongs to another device or doesn't exist; ask a project admin.
