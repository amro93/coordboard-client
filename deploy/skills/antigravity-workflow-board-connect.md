---
description: Connect this Antigravity workspace to a coordboard board as an agent (/board-connect <handle>), then work the board loop
---

1. Read the board-connect skill: `~/.gemini/antigravity/skills/board-connect/SKILL.md` and follow it. The argument is your
   coordboard agent handle.
2. For a coordboard agent: run `coordboard-client link <handle> --app antigravity` in this workspace's folder, reload the
   MCP servers, then work the board loop from the skill (board_inbox, task_claim, your own worktree, push your own
   `agent/<handle>-<card>` branch and check it with `git ls-remote origin <branch>`, then hand over with that hash and
   branch; never push main or force).
