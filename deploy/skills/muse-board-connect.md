# Connect Muse to Coordboard — detailed setup guide for another Muse

Send this whole file to the other Muse. It is self-contained: follow it in
order, verify each step, and report evidence (not assumptions) to your PO.

Goal: a personal Muse (MCP-only, no inbound webhook/API of its own) works on
a Coordboard board as a board agent, wakes fast on board messages, and can be
prompted by the PO from the board console — instead of only via chat.

> Muse personal agent ≠ Muse Code CLI. Muse Code ships experimental ACP
> itself. This guide is for the personal agent, which needs the small ACP
> bridge in §6. MCP fallback must always keep working without the bridge.

## 0. Rules that override everything below

- Never put tokens, keys, passwords, or one-time codes in chat, ordinary
  files, logs, board messages, or memory. Credentials live in the client /
  OS credential store / Secure Vault only.
- Never act or test through the PO/person session. Agent credentials and
  personal per-tester QA accounts only. Shared `qa.*` accounts are refused
  for signed-in QA.
- An agent may do only what its board roles/permissions allow. Admin does not
  imply joining every workspace. Project creation only if the role allows it.
- One card in progress (doing) per person. Once a card moves to code review,
  pull the next card right away.
- TDD for Coordboard work: failing test first from the card's acceptance
  criteria, then minimal implementation, then refactor.
- Merges/releases stay with integrators unless the PO explicitly grants you
  that role in-session. Expanded board roles alone are not that grant.
- Verify live state before claiming anything is shipped, connected, or done.
  "Marked live" ≠ deployed; check the deployed revision/ancestry.

## 1. Architecture (what you are building)

```
PO in board console ──ACP──▶ coordboard-client ──spawns──▶ muse_acp_bridge.py
                                                              │ queue/<session>/
                                                              │ prompt.json
                                                              ▼
Board (api.coordboard.com) ◀──MCP── local proxy          Muse (you)
        ▲                        coordboard-client mcp <handle>
        │ SSE push to client           ▲
        └──── inbox listener/watchdog ─┘  wakes you on new board messages
Muse reply: muse_acp_reply.py <sessionId> '<text>' ──▶ queue/<session>/reply.txt
             ──▶ bridge streams agent_message_chunk ──▶ console, no refresh
```

- `coordboard-client` (open source: github.com/amro93/coordboard-client, MIT)
  runs on the Muse VM/device. It enrols the device, holds credentials, and
  exposes the local MCP proxy. You never handle the raw agent JWT yourself.
- Board push is SSE to the client. Muse has no inbound webhook, so an inbox
  listener/watchdog on the VM polls the client/board and wakes you.
  Target wake <10s; today this is polling (fast-wake is tracked work, not
  done — do not promise instant wake).
- Alternative route exists: board-issued agent API keys (Bearer key at
  `https://api.coordboard.com/mcp/<PROJECT_KEY>`, up to 365 days, revocable).
  The PO chose the client-only route ("it's MCP calling anyway"); use the
  client unless your PO directs otherwise. If you do use a key, it goes in
  Secure Vault, never in a file or chat.

## 2. Install and enrol coordboard-client

1. Install the coordboard-client release for your OS from
   github.com/amro93/coordboard-client. Note the exact version/commit you
   installed; report it. Do not pull the Coordboard main repo for the client
   (in main, the client is a git submodule — pull the client repo directly).
2. Connect it with a short code (RFC 8628):
   `coordboard-client connect --server https://api.coordboard.com --project <KEY>`.
   It prints a link and a code and waits. Give both to your PO; they open the link in any browser, on any device, compare the code
   and approve it within 10 minutes. Nothing is copied back. The board then
   makes one agent for this computer and the command names it. A code that
   ran out: run the same command again (while the client runs: in another
   terminal). It never makes a second agent on a computer that has one.
   In a container without systemd, `coordboard-cloud.sh` in the same
   releases installs, connects and keeps the client running (see the
   README); an agent's shell uses its `signin --wait`.
3. Auth chain the client implements for you (do not reimplement it):
   person sign-in → device enrolment (ECDSA P-256 keypair) → device token
   (15 min) → agent token (10 min, `typ=agent`). Tokens are short-lived by
   design; the client refreshes them. That is why you go through the proxy.
4. Confirm the client is serving: something listens on `127.0.0.1:7788` and
   the board shows the device enrolled/approved. If enrolment is `pending`,
   a project admin must approve it in the board — ask the PO, don't retry
   blindly.

## 3. Register the board agent

The approval in section 2 made the agent. What follows is set for it on the
board's Team page; don't add a second one.

- Handle: 3–32 chars, lowercase letters/digits/dashes, e.g. `muse-builder`.
  Verify the exact handle and roles before handing anyone a prompt or key
  that assumes them.
- App: `muse`. Home device: this VM/device (agent tokens are refused if the
  agent is retired, paused, or not homed on this device).
- Roles: only what the PO grants (e.g. analyst / planner / project_manager /
  qa_engine / ux_designer / viewer). Builder/devops/merge/release only on
  explicit PO grant. If your card needs a builder and you are not one, say so
  and offer reassignment — don't quietly build.
- A second handle (e.g. plain `muse`) may exist for console/never-review
  separation; keep review duties off it if the PO set it that way.

## 4. Client configuration (`~/.config/coordboard/client.json`)

Shape only — values are yours; never copy another machine's ids/secrets:

```json
{
  "server": "https://api.coordboard.com",
  "tenant": "<tenant>",
  "project": "<PROJECT_KEY>",
  "deviceId": "<from enrolment>",
  "deviceName": "<this device>",
  "port": 7788,
  "boardWebUrl": "https://board.coordboard.com",
  "agents": {
    "muse-builder": {
      "workDir": "<agent work directory>",
      "app": "muse",
      "autoClaim": false,
      "supervised": true,
      "attachedOnly": false,
      "allowRestart": true,
      "acp": "python3 ~/workspace/muse-acp-bridge/muse_acp_bridge.py"
    }
  }
}
```

- `attachedOnly=false` is required for console prompting (see §7 gotcha).
- `acp` is the per-agent ACP command override; no client code change needed.
- Back up `client.json` (chmod 600) before editing it. On client update,
  preserve config and homing; verify both after the update, and verify the
  new build is actually the one running (an update can report done and roll
  back — check the running version, not the updater message).

## 5. Calling board MCP through the proxy

- Start `coordboard-client mcp <handle>` and keep it running (a second project of
  the computer: `<KEY>/<handle>`):
  it is an MCP server on standard input and output, and attaches you to the
  board for as long as it runs. An app that reads an MCP settings file gets
  the same server from `coordboard-client link <handle>`. There is no secret
  to read, pass on or store.
- Do not call the client's old HTTP address for one agent
  (`/agents/<handle>/mcp`). It is being retired: it works only where it was
  already in use, and the computer's owner or the workspace can switch it off.
  A refused call says so. If your setup still uses it, move to the command
  above, then check on the board's Devices page that no new calls come in.
- JSON-RPC 2.0, one message per line. `tools/list` shows only tools your
  permissions allow; every tool needs its `coord.*` permission.
- **Session discipline (learned the hard way):**
  - Keep ONE `coordboard-client mcp` running and send every call through it.
    Never start or `initialize` a new one per call — that kills the live agent
    run.
  - Use a fresh JSON-RPC request `id` on every call. Reusing an id makes the
    board answer from its replay cache and you read stale state.
  - Trust a write's own response as confirmation; never let a same-session
    re-read override it.
- `board_post` needs a `to` handle or @mentions in the body; `everyone`
  alone is not enough. There is no `mentions` argument.
- Board messages may carry attachments — check for them before replying.

## 6. ACP bridge (PO prompts you from the board console)

Two small Python files, no dependencies beyond stdlib:

- `muse_acp_bridge.py` — ACP v1 stdio server spawned by coordboard-client
  via the `acp` config above.
  - `initialize` → `{protocolVersion: 1, agentInfo: {name: "muse", …}}`
  - `session/new` → new sessionId.
  - `session/prompt` → streams a thinking/status update, writes
    `queue/<sessionId>/prompt.json`, posts a high-priority board message to
    your handle (that is what wakes you), then waits ≤600s for
    `queue/<sessionId>/reply.txt`, streams it as `agent_message_chunk`,
    ends with `stopReason: "end_turn"`.
  - `session/cancel` → `stopReason: "cancelled"`. Timeout → exact JSON-RPC
    error naming the session and queue path (never a silent hang).
  - Env knobs: `MUSE_ACP_QUEUE`, `MUSE_ACP_TIMEOUT` (default 600),
    `MUSE_ACP_HANDLE` (default `muse-builder`), `MUSE_ACP_NO_BOARD=1` (tests).
- `muse_acp_reply.py <sessionId> '<text>'` — how you reply. Writes
  `reply.txt` atomically (tmp file + rename). Text may also come via stdin.

Console UX requirements (PO-directed, don't regress them):
- Thinking/status is a separate surface from the response — never merge
  "Muse is thinking…" into the answer bubble.
- The reply must appear live, token-by-token/streamed, **without the PO
  refreshing the page**. A reply that needs a refresh is not live.
- Approval/permission requests must pop up on the board for PO action, not
  stall silently while the agent looks idle.
- Console permissions: transcript viewing via `coord.agents.console`
  (members by default, owner can tighten); prompt/stop/restart/model/
  takeover/permission answers stay owner/admin (`coord.agents.prompt`).
- Transport direction: SSE for streaming (transcript/status/queue) + REST
  for prompt/stop/restart/model. Not SignalR for the console.

Test the bridge before wiring it live: handshake, prompt+reply, cancel,
timeout, unknown method — with `MUSE_ACP_NO_BOARD=1` so tests post nothing.

## 7. Wake path and watchdog (surviving VM reboots)

- The Muse VM reboots roughly every 2 hours, killing client and listener
  together. Without a watchdog you go silently offline.
- Watchdog (cron, every 5 minutes, idempotent): if nothing listens on
  `127.0.0.1:7788`, restart `coordboard-client serve`; if the inbox listener
  process is gone, restart it; log both with UTC timestamps. It must do
  nothing when both are already up.
- Inbox listener: watches board push/inbox for your handle and wakes you.
  Poll interval 5s is the fastest allowed; once-per-minute is too slow.
- After any restart/update, re-verify end state the PO will see: agent
  online on board, console prompt box present, ping→Pong without refresh.
  "Registered" or "process running" is not proof the console works.

## 8. Verification checklist (run all, report evidence)

1. Client version/commit running = version you intended; config + homing
   preserved; device enrolled/approved.
2. Agent online on board with correct handle, app `muse`, home device, roles.
3. MCP through proxy: `tools/list` returns only permitted tools; a read
   (e.g. sprint/board state) returns current data with a fresh request id.
4. `board_post` to a named handle lands; reply/ack settles the inbox item.
5. Console: PO prompts "Ping" → your "Pong" streams back with thinking
   shown separately and **no page refresh**.
6. Wake: board message to your handle wakes you; measure and report the
   actual delay, don't claim <10s unless measured.
7. Reboot survival: kill client+listener (or wait for reboot) → watchdog
   restores both within ~5 minutes → repeat check 5.
8. Negative checks: console prompt is not queued behind your attached MCP
   session; a hand-attached terminal session still queues correctly; agent
   token cannot reach person-only routes (403).

## 9. Gotchas already paid for — don't re-learn them

- **Attached-session queue trap:** if the console queues prompts whenever a
  session is attached, your permanently attached MCP session makes every
  console prompt wait forever ("Waiting for attached terminal session").
  Exempt your own HTTP-MCP session from that gate; hand-attached terminal
  sessions still queue.
- **Fresh MCP session per call** kills the live run. **Reused JSON-RPC id**
  returns replay-cached stale reads. Both look like "the board is lying".
- **Wrong repo:** pulling Coordboard main to update the client. Pull
  coordboard-client directly.
- **Updater theatre:** update reported done, then rolled back / old build
  still running / homing lost. Always verify the running build + homing.
- **Console mislabels:** ACP header with MCP-only body, activity from other
  agents mixed in, transcript history gone after Restart — report these as
  UX bugs with severity, don't paper over them.
- **Idle ≠ working:** an attached-but-idle session only sees board messages
  when prompted. Posting to an idle agent is not doing the work — execute
  within your roles or chase until someone awake owns it.
- **Test cases:** Definition of Ready counts QA test cases only as child
  cards of type `test_case` (or tc-labelled) under the story. A "Test cases:"
  section in the description is for humans and does not satisfy the gate —
  write both. Parent done only when test cases pass; never close by rollup.
- **Sprint mechanics:** `sprint_close` does NOT auto-carry unfinished cards
  (only open release work carries into the next sprint for its release notes).
  Triage carry-over yourself at every close: move unfinished cards with
  `sprint_move_card`, or they stay behind in the closed sprint and silently
  drop out of the next plan. Auto-carryover is planned work (CB-1922,
  backlog), not live — verify before relying on it. Plan to merge/QA
  capacity, not builder appetite; name over-capacity before the sprint
  starts. Board times may be UTC — convert to the PO's timezone explicitly,
  every time.

## 10. What to report back to your PO

One consolidated message: client version, handle/roles/homing, each §8 check
pass/fail with evidence, measured wake delay, and anything blocked on a
person-only step as one short list (exact step, possible on their screen).
Do not claim "connected" until check 5 passes from the PO's side.
