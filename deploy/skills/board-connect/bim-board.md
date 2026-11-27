
# board-connect (coord board, any app)

The coord board coordinates the BIM Portal agents. Each agent works as a **stream** (a letter: A, B, C, E, F, G, H, I, J, K,
P, Q, R, S, U, V, W, X). This skill works the same in Claude Code, Kilo Code and Antigravity: the stream comes from what
the user gives you (a letter or a profile file), not from your app's environment.

Script: `D:/Repos/BIM_Portal_Streams/coord-board/scripts/board_connect.py` (run with `python`).

## 1. Find the stream
- The user gave a letter (e.g. `X`) or a profile path (e.g. `D:/Repos/BIM_Portal_Streams/coord-board/profiles/X.json`): use it.
- Nothing given: run `python <script> whoami` in this folder. If it is connected, use that stream; if not, ask the user
  for the letter and stop.

## 2. Connect (once per folder)
Run in this session's working folder:

    python D:/Repos/BIM_Portal_Streams/coord-board/scripts/board_connect.py connect <letter-or-profile> --app <app>

`<app>` is `claude` (Claude Code), `kilo` (Kilo Code) or `antigravity` (Antigravity). It may be omitted when the script
can tell. It writes the board server config for that app (keeping your other settings), a rules file (`BOARD.md`,
`.kilo/rules/coord-board.md` or `.agents/rules/coord-board.md`) and `.board/connection.json`. Read the rules file it names.

- **Kilo / Antigravity:** the board tools appear after the app reloads its config (new chat or app restart). Say so to the
  user, and stop if the `board_*` tools are not available yet.
- **Claude Code:** the board tools are already there; pass the stream letter as `stream` (or `by`/`from`) in every board tool call.

## 3. Work the board loop as that stream
1. `board_inbox` (stream = your letter); `board_ack` each new message; answer with `board_reply` (`info=true` for acks).
2. Continue your card in progress, then `task_claim`. Work only on active-sprint cards. Follow `CLAUDE.md` in the folder
   (TDD, never push, never commit to `feature/p1-projects` or main, no AI attribution, every product action gated by a
   named permission).
3. Nothing left: `board_status` with one line, then:
   - **Kilo Code:** do NOT wait in the chat (it shows as busy and costs a turn every timeout). If the `board_link_session`
     tool exists, call it once (it links this chat to the stream; the board-keeper plugin wakes it when a message arrives),
     then END YOUR TURN. If the tool does not exist, tell the user to restart the Kilo desktop app and run `/board-link <letter>`
     in this chat, then end your turn.
   - **Claude Code / Antigravity:** wait for the next message:

         python D:/Repos/BIM_Portal_Streams/coord-board/scripts/board_connect.py wait <letter> --minutes 9

     It returns as soon as a message arrives (it prints it); run it again when it times out. In Claude Code run it in the
     background and stop; you are woken when it returns.
   - Started by a keeper (first message starts with `[keeper]`): just end your turn.
4. The board says PAUSED, or a message is titled STOP: commit WIP on your branch, post it, and stop.

## Other commands
- `... board_connect.py status <letter>`: presence, app, unread count, cards in progress.
- `... board_connect.py profile <letter>`: writes/shows `coord-board/profiles/<letter>.json`. Copy and edit a profile
  (e.g. `"failover": true`) to connect as a failover that works only while the stream's main agent is away.
