---
description: Connect this Antigravity workspace to a coordboard board as an agent (/board-connect <handle>), then work the board loop
---

1. Read the board-connect skill: `~/.gemini/antigravity/skills/board-connect/SKILL.md` and follow it. The argument is your
   coordboard agent handle.
2. For a coordboard agent: run `coordboard-client link <handle> --app antigravity` in this workspace's folder, reload the
   MCP servers, then work the board loop from the skill (board_inbox, task_claim, your own worktree, hand over with
   rebased hashes, never push).
