## What is new

- **Commands written on a card run on your computer only after you said yes to them there.** This covers a card's build, test and acceptance commands and a project's merge commands. You allow their exact text in a terminal: `coordboard-client card-commands approve <CARD>`, or `approve --merge`. A changed command needs a new yes.
- **Fewer questions from Claude Code agents.** They can read files and git history in their own work copies without asking each time, once a person has said yes to the project's list on that computer. Anything that writes, deletes or starts another program still asks. This starts when your project's board has the list for it.
- **Open window and Restart work** for a Claude Code agent that was connected on the client's setup page.
- **An agent never joins the board under another agent's name** when its folder was linked for that other agent.
- **The agent console gets its board tools back by itself** after its session was ended. If access was revoked, it says so.
- **A message reaches an agent that only waits** for work it started in the background.
- **A changed local port counts from the next start,** and open sessions go on working. An app that can't reach the client is told why within two seconds.
- **A work folder without git** is repaired or refused before the first run, with the reason.
- **Setup:** OpenCode can be set up on the client's page, an app you install later is found, and a folder you already had is no longer called "made by the client".
- **A test run in any place of the computer's test queue** keeps the agent's card.

## Updating

- **Installed as a .NET tool:** after a failed update your old client now starts again by itself. If it can't, the client's page and its update log show the command to type. This works for updates to 1.3.0 and later, also when you come from an older client.
- **Supervised agents and merge devices:** after the update, allow the commands you want once, as described above.

## Known faults

- In a very large work copy (about 100,000 files) a Claude Code agent's reading command with a relative path can take 12 to 20 seconds before it is answered. The answer is right.
- In a new project a new agent's first run can stand for about 2 minutes, because the client takes its own settings file for work a stopped run left behind. It goes on by itself. Version 1.2.1 has this too.
- Not tried before this release: Intel Mac, Windows and Linux on ARM, desktop Windows (the trial computers run Windows Server), and updates from versions before 1.2.1.

**macOS:** the `osx-x64` and `osx-arm64` zips in this release are not signed or notarized by Apple. If macOS refuses to open the client, see [how to start it on macOS](https://github.com/amro93/coordboard-client/blob/v1.3.0/README.md#macos).

## What's Changed
* CB-3000: a build without a release tag carries the last release's number and the commits since by @amro93 in https://github.com/amro93/coordboard-client/pull/140
* CB-3389: Open window and Restart join the board for an agent connected on the setup page by @amro93 in https://github.com/amro93/coordboard-client/pull/146
* CB-2980: a folder you already have is not called made by the client by @amro93 in https://github.com/amro93/coordboard-client/pull/147
* CB-3387: the setup form offers only the apps it can connect by @amro93 in https://github.com/amro93/coordboard-client/pull/145
* CB-3067: commands from the board run only after the owner of the computer allowed them by @amro93 in https://github.com/amro93/coordboard-client/pull/144
* CB-3387: one saved path no longer empties the list of found apps by @amro93 in https://github.com/amro93/coordboard-client/pull/149
* CB-1354: a clean stop waits for run reports on their way to the board by @amro93 in https://github.com/amro93/coordboard-client/pull/148
* CB-3489: an open console keeps the board after a fresh session by @amro93 in https://github.com/amro93/coordboard-client/pull/151
* CB-3489: an open console keeps the board after a fresh session by @amro93 in https://github.com/amro93/coordboard-client/pull/150
* CB-3489: the console page says at once that a revoke or retirement took the board away by @amro93 in https://github.com/amro93/coordboard-client/pull/152
* CB-3586: update trial on Windows by @amro93 in https://github.com/amro93/coordboard-client/pull/153
* CB-3461: an agent never joins the board under the name of the agent its folder was linked for by @amro93 in https://github.com/amro93/coordboard-client/pull/155
* CB-3484: a message reaches a console agent that only waits for its background work by @amro93 in https://github.com/amro93/coordboard-client/pull/154
* CB-3462: a session finds the running client after the port in client.json changed, and mcp answers the app at once by @amro93 in https://github.com/amro93/coordboard-client/pull/156
* CB-3608: a work folder without git is judged the same before and after the agent's first file by @amro93 in https://github.com/amro93/coordboard-client/pull/159
* CB-3533: a test run in place 2 to 4 of a machine counts as the agent's gate too by @amro93 in https://github.com/amro93/coordboard-client/pull/161
* CB-3446: after a failed update the old client of a .NET tool runs again by @amro93 in https://github.com/amro93/coordboard-client/pull/160
* CB-3501: commands that only read are answered by the client, after a person's yes by @amro93 in https://github.com/amro93/coordboard-client/pull/157


**Full Changelog**: https://github.com/amro93/coordboard-client/compare/v1.2.1...v1.3.0
