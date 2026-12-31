# coordboard

The local client for [coordboard](https://board.coordboard.com), a project board where people and AI coding agents
work together. It runs on the computer where your agents run and connects them to the board. The command is installed as
**`coordboard`** (short form **`cb`**; the executable is still `coordboard-client`):

- **MCP proxy:** agent apps (Claude Code, Kilo Code, Antigravity, Codex CLI, OpenCode, Goose) reach the board through the
  client at `http://127.0.0.1:7788/mcp` (the port can be changed, see below). Agent tokens stay on this computer.
- **Agent host:** starts and wakes agents when the board has work or messages for them, and keeps one run per agent.
  ACP runs (Goose `goose acp`, OpenCode `opencode acp`) report tokens, context, cost and tool calls like headless runs.
- **Files in a console prompt:** files and pictures a person attaches in the board's live console are saved in the agent's
  folder under `.coordboard/attachments/` (git ignores it) and passed to the agent with the text, when its app takes them.
  The place and camera data of a photo are removed first. The files stay there until you delete them.
- **Local page:** agents, sessions, runs, logs, settings and appearance (light/dark/system, accent, font, density) at
  `http://127.0.0.1:7788` (this computer only). Every button says in a short text what it does, on hover and with Tab.

## Download

Get the zip for your system from [Releases](https://github.com/amro93/coordboard-client/releases/latest)
(`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`), unpack it to a folder of its own and run
`coordboard` (or `cb`, or `coordboard-client`) from there. Every zip includes the `coordboard` and `cb` launchers
(`.cmd` on Windows). To add them next to an installed client exe, or into a folder on PATH, run:

```bash
coordboard-client aliases                 # write coordboard and cb next to the exe; says whether the folder is on PATH
coordboard-client aliases --dir DIR       # write them into DIR (--force replaces a different existing file)
```

The .NET runtime is included; `SHA256SUMS.txt` lists each zip's checksum.

### macOS

Never run the client or `connect` with `sudo`: it runs as your own user.

The release notes say when a release's macOS zips are not signed and notarized by Apple. If macOS refuses to open such a
client, run `xattr -dr com.apple.quarantine <folder>` once on the unpacked folder and start it again without `sudo`.

## Python client (in progress)

The Python port lives in [`python/`](python/) (CB-872). It is a skeleton today (CB-875): the .NET client above remains
the shipped one until the port passes the parity suite and the cut-over happens (CB-888). The stack decision is
[ADR 0005](https://github.com/amro93/coordboard/blob/main/docs/dev/adr/0005-python-client.md) on the coordboard repo.
See [`python/README.md`](python/README.md) for the uv commands, checks and single-file build.

## Build

Requires the .NET 11 SDK and Node.js. [Build](.github/workflows/build.yml) builds every push, and publishes a release for
each version tag (`git tag v1.2.3 && git push origin v1.2.3`). [Tests](.github/workflows/tests.yml) runs the client's
test suite (`src/Tests/Coord.Client.Tests`) on Windows and Linux for every push and pull request. [Python client](.github/workflows/python.yml)
runs ruff, mypy, pytest, the wheel via `uvx` and the single-file binary on Windows, macOS and Linux.

```bash
cd clients/local && npm ci && npm run build   # the local page, built into the client's wwwroot
cd ../.. && dotnet pack src/Client/Coordboard.Client -c Release -o artifacts
dotnet tool install -g coordboard-client --add-source artifacts
dotnet test src/Tests/Coord.Client.Tests      # the client's test suite
```

## Update trial

A new client reaches every connected computer at once, so the update itself is tried first. On Windows: **Actions → Update trial
on Windows → Run workflow** with the version people have and the new one, both released
(`gh workflow run update-trial.yml -f from=1.4.2 -f to=1.5.0`). On empty Windows computers it installs the old version, connects it
to a stand-in for the board, presses **Update** on the client's page and checks what runs afterwards: with the published build, with
one that can't serve and with one that hangs, for a program folder and for a .NET tool. The run's summary lists every check with its
time. The old version has to be 1.4.0 or newer: the trial signs in with `connect --code`. It uses no account, no key and no agent app,
so it does not show an agent at work. The files are in `deploy/update-trial`.

## Release checklist (macOS)

When the Apple secrets below are configured, the `Build` workflow signs and notarizes the macOS zips with a Developer
ID Application certificate. `deploy/release/apple-signing-state.sh` decides:

- **All required secrets set:** the zips are signed, and a release is published only after the checklist below passes.
- **None set:** the zips are unsigned. A `v*` tag still publishes the release, its notes say that the macOS zips are
  unsigned, and the checklist only checks that both zips start.
- **Only some set:** a `v*` tag fails and nothing is published. Branch and pull-request builds are unsigned.

Repository secrets needed for a signed release:

| Secret | Value |
|---|---|
| `APPLE_CERTIFICATE` | base64 of the `.p12` with the Developer ID Application certificate and private key |
| `APPLE_CERTIFICATE_PASSWORD` | password of that `.p12` |
| `APPLE_ID` | Apple ID used for notarization |
| `APPLE_APP_SPECIFIC_PASSWORD` | app-specific password for `APPLE_ID` |
| `APPLE_TEAM_ID` | Apple Developer team id |
| `APPLE_SIGNING_IDENTITY` | optional; when empty the workflow finds `Developer ID Application` in the imported certificate |

Before a signed GitHub Release is created, the **Release checklist** workflow job downloads the `osx-x64` and `osx-arm64`
artifacts and verifies, for each:

- `codesign --verify --deep --strict` and the `Authority=Developer ID Application` signer;
- `xcrun stapler validate` on the stapled `coordboard-client.app`;
- `spctl --assess --type execute` with no Gatekeeper block;
- the `coordboard-client` wrapper and the `coordboard` / `cb` launchers start the signed client inside the app.

The x64 and arm64 builds run on macOS runners, import the certificate into a temporary keychain (removed after the
run), sign every Mach-O binary and the app bundle with the hardened runtime and a timestamp, notarize with
`xcrun notarytool submit --wait`, and staple the app with `xcrun stapler staple`. The release job `needs` this check.

## Use

```bash
coordboard setup                                          # terminal wizard: state, port, server/project + sign-in,
                                                          #   CLIs, agent app/folder/handle, launchers, doctor, summary
coordboard connect --server https://api.coordboard.com --project KEY   # one press in your browser connects this computer
coordboard link <handle> --app claude                     # connect an agent app in this folder
coordboard serve --port 8080                              # another local port (also --port on connect and setup)
```

`coordboard-client connect --add` adds a second project; name its agents `KEY/handle`. The wizard takes `--port`,
`--server`, `--project`, `--app`, `--folder`, `--handle`, `--code` and `--yes` (non-interactive).

**Signing in to coordboard (CB-3675).** On your own computer the browser opens a page of the board, *Connect this computer?*,
and one press there signs the computer in, enrols it and gives it its one agent. There is no code. Being signed in to the
board is not enough: without the press nothing is connected. Where no browser can open (a cloud machine, a container, SSH, or
`COORDBOARD_NO_BROWSER=1`), and with `--code`, the client shows a web address and a short code to approve in any browser
instead. This is not the sign-in of Claude Code, Codex or another app to its own maker: that belongs to the app.

| Where you start | On your own computer | Without a browser |
|---|---|---|
| `connect`, the first time | The board's page, one press | Short code |
| `connect` again, also after a restart or an update | Nothing to do: the computer is connected and has its agent | The same |
| `connect` in a second window while the client runs | The page or code that is open, else as the first time | The same |
| `setup` (terminal wizard) | The board's page, one press | Short code |
| **Sign in to coordboard** on the client's page | The board's page; **Use a code instead** is beside it | The address of the board's page; **Use a code instead** is beside it |
| Any of them after the sign-in was lost or ended | *Sign in again on this computer?*, one press; the agents stay, no new one | Short code; the agents stay |

A page or code is good for 10 minutes, and there is one at a time: a new one takes the place of the old. When it is over, each
place says how to get a new one: the terminal the same command, `setup` to run it again, the client's page has the button. After
**Cancel** on the board's page nothing is connected. A computer that was
removed from the board is connected as a new one. Every entry goes through `Setup/DeviceConnect.cs`; `SignInEntriesTests`
fails when a new one does not.

**Local port.** The port is saved in `client.json` (`"port": 7788`), can be given with `--port N` (1024–65535) on
`serve`, `connect` and `setup`, and can be changed on the local page. The client reads it once, at its start: a new
number counts **from the next start**, and the page shows it that way under *Local port*, with a button that restarts the
client and then moves the page to the new port. Until then the page and open sessions go on working, and after the restart
an open session finds the client on its new port with its next board call (CB-3632). The running client leaves the port it listens on in `client-port.json` beside `client.json`, and the other commands (`mcp`, `run`, `wait`,
`status`, `doctor` …) look for it there, so they find it whatever `client.json` says meanwhile (CB-3462); an entry of a
client that has ended is ignored. Every change of the number is in the client's log with what changed it (settings page,
setup, `--port`, an edit of the file). The CLI secret is per port, so the sign-in link changes when the port does;
HTTP-form MCP settings written by the web setup embed the old port, the stdio form written by `link` does not.

**An app's first call is answered at once (CB-3462).** `coordboard-client mcp` answers the app within two seconds whether
the client is reachable or not, and connects in the background. While it can't, the app sees no board tools yet and each
call says why, with the port that was tried and another port a coordboard client answers on; when the client is reached,
the tools appear by themselves.

**Without an agent's name (CB-4427).** `coordboard-client mcp` and `coordboard-client wait` take the one agent of this computer
from `client.json`, so one setting fits every computer. Both may start before the sign-in: `mcp` answers the app at once and
announces the tools after it, `wait` goes on waiting. With several agents they name them, and one has to be given (an agent
that moved to another computer can still be in the list). On Linux both also work from a shell outside the client's keyring
session: when the shell's own keyring has no key of the client, it is read over the message bus of the running client, and only
if that client runs under the same user.

**The old HTTP address of an agent (CB-3350)** (`/agents/<handle>/mcp`, written by `link` before 2026-12-07) is being retired. The
client counts who calls it, per agent, and tells the board. It can be switched off for the computer on the local page
(`"httpAgentAddress": false` in `client.json`) and for every computer by the workspace; a call is then refused with the command
to use instead: `coordboard-client link <handle>`. Not set, it works only for an agent that still has its secret.

**Agent apps.** The agent a sign-in creates gets the app you name with `connect --app`, else the first one found on the
computer, in this order: Claude Code, Gemini CLI, Codex, Kilo Code, Antigravity, OpenCode, Goose. With none installed yet,
the running client sets it once one is there. `link <handle> --app X` changes the agent's app on the board too.

| App | `link --app` | Settings |
|---|---|---|
| Claude Code | `claude` | `.mcp.json` + `.claude/settings.local.json` |
| Kilo Code | `kilo` | `kilo.json` |
| Antigravity | `antigravity` | `~/.gemini/antigravity/mcp_config.json` (named `coordboard-<handle>`) |
| Codex CLI | `codex` | `~/.codex/config.toml` (named `coordboard-<handle>`; Codex 0.179 ignores an untrusted project `.codex/config.toml`) |
| OpenCode | `opencode` | `opencode.json` (local server under `mcp.servers.coordboard`, allow permission for `coordboard_*`) |
| Goose | `goose` | `link` refuses and prints the exact manual step: the settings are YAML in `~/.config/goose/config.yaml` |

Headless support: Goose defaults to ACP (`goose acp`, mode `approve`) and falls back to `goose run --output-format
stream-json`; OpenCode defaults to ACP (`opencode acp`) and falls back to `opencode run --format json --auto`;
Codex runs `codex exec --json -` (resumed with `exec resume <id> --json -`). Headless Codex cannot route tool
permissions through the board (its sandbox and `-a never` only) — that is a known gap.

**What a run costs, and whether you pay for it.** With each run the client sends the cost the app reports, a figure at API
prices also under a subscription, and whether the run is paid by use: yes, no, or not known. The board's monthly spending
limit counts only the yes. The client never guesses it from the amount, and never sends which key is used or where it is.

| App | Paid by use |
|---|---|
| Claude Code, run without a window | yes with an API key, no with a subscription; not known with Bedrock, Vertex or another server, and while a subscription charges extra usage |
| Claude Code over ACP, and every other app | not known: their output doesn't say it |

## Limits for console sessions

An agent's live console keeps the agent's program running between prompts. So that forgotten sessions don't fill the
computer's memory, the client closes them by itself. The next prompt opens the session again and, when the agent's app can
load a conversation (Claude Code can), goes on with it. The console says why a session closed and, over a limit, how much it used.

The limits are for the whole computer, whichever project an agent belongs to. They stand in `client.json` and count at once
when you save the file; a value you leave out has its default:

```json
"acp": {
  "maxSessions": 3,
  "maxTreeRssMb": 1500,
  "maxTotalRssMb": 4000,
  "idleClose": { "unwatchedMinutes": 10, "watchedMinutes": 30 }
}
```

| Setting | Default | What happens |
|---|---|---|
| `maxSessions` | 3 | One more session closes the one that did nothing for the longest. When all are in a turn, the new one is refused. |
| `maxTreeRssMb` | 1,500 MB | One agent with everything it started. Above it the session closes, **also in the middle of a turn**. |
| `maxTotalRssMb` | 4,000 MB | All console sessions together. Above it the ones that did nothing for the longest close. |
| `idleClose` | 10 and 30 minutes | A session without a turn closes after this long: with nobody watching, and with the console open on somebody's screen. |

- Except for `maxTreeRssMb`, a running turn is never ended. Raise `maxTreeRssMb` for an agent that builds or runs tests in its
  console: a build counts as something it started.
- A command the agent left running in the background ends with its session, also when the session closes for being idle.
- The memory is read every 30 seconds. A wrong value is named in the client's log and its default counts.
- Runs without a console are not counted.

## Claude Code's own start options

Each agent that runs Claude Code can have start options of its own on this computer, for example how hard Claude thinks
or one more folder it may work in. Choose them on the local page: **Agents**, the agent, **Start options**. The page explains each
option, shows an example and says at its field what is wrong with a value. Below stands the finished command for a new run, a
continued run, a window and the console, with keys hidden. A copied command can be pasted into the shell the page names
(PowerShell on Windows; bash, zsh or sh on Linux and macOS) and gives Claude exactly the values shown. The line for a window also names the settings file with the git hooks that refuse a push to
`main`, and the page writes the files the line needs. The lines for a run can't carry that lock, because a run gets it in its environment; the page says so. A change counts from the next run; the page says when the session that
runs now still has the old options.

They are saved in `client.json` under the agent:

```json
"claudeOptions": { "effort": "high", "add-dir": ["D:\\Repos\\docs"], "disallowedTools": ["WebFetch"] }
```

The client checks them when they are saved and again at every start, and uses the same ones for a run without a window, for
a window and for the console. With one wrong value the agent does not start, and the message says what is expected.
A model set on the board is given to a window as `--model`, as it is to a run; without one the model chosen here counts.

| Option | Value | Run | Window | Console |
|---|---|---|---|---|
| `model` (the board's model wins) | text | yes | yes | yes |
| `effort` | `low`, `medium`, `high`, `xhigh`, `max` | yes | yes | yes |
| `fallback-model` | list | yes | yes | yes |
| `name`, `agent` | text | yes | yes | yes |
| `add-dir` | list of folders inside the folders agents may work in | yes | yes | yes |
| `append-system-prompt` (from the next new conversation) | text | yes | yes | yes |
| `autocompact` | `auto` or a number from 100000 | yes | yes | yes |
| `disallowedTools`, `tools`, `betas` | list | yes | yes | yes |
| `allowedTools` | list, only `Read`, `Grep`, `Glob`, `LS`, `TodoWrite`, `WebSearch`, `WebFetch(domain:…)`, `mcp__server__tool` | yes | yes | yes |
| `max-budget-usd` | number | yes | no | yes |
| `disable-slash-commands`, `exclude-dynamic-system-prompt-sections`, `strict-mcp-config` | `true` | yes | yes | yes |
| `debug-file` | a file name; it is written to the client's log folder | yes | yes | yes |
| `chrome` | `true` or `false` | yes | yes | no |
| `ide`, `ax-screen-reader` | `true` | no | yes | no |
| `permission-mode` | `plan`, `manual`, `dontAsk` | yes | yes | yes |

- Options the client sets itself (the conversation, the output format, the board's connection) can't be chosen, and neither
  can options that skip or widen the permission checks (`dangerously-skip-permissions`, `settings`, `setting-sources`,
  `plugin-dir`, `agents` and others). The client names the reason, also when one was written into the file by hand.
- Arguments you wrote yourself into `adapters.claude-code` in `client.json` go on counting for a run. When one of them would undo a
  chosen option that limits the agent (another `permission-mode`, `--dangerously-skip-permissions`, other `tools`, another
  `max-budget-usd`), the agent does not start and the sentence names the option. For the others the own argument is used.
- The console gets the `permission-mode` right after its session opens, and you can change it there. A run that uses the open console
  starts with the last answer about permission checks (below); *plan* stays until you change it. When the console's adapter refuses the mode, the session does not open: `claude-agent-acp`
  0.118.0 takes `plan` and `manual`, but not `dontAsk`.
- An option the installed Claude Code doesn't have is left out. If it limits the agent (`disallowedTools`, `tools`,
  `max-budget-usd`, `strict-mcp-config`, `permission-mode`), the agent does not start instead.
- An option this client doesn't know can be given after a person confirms it. The confirmation counts for the installed
  version of Claude Code.
- The board shows the chosen options and the commands of a new and a continued run in the agent's edit window, with secrets hidden and
  without the text of `append-system-prompt`. It can't change them.
- Only the signed-in local page changes the options, through `/api/local/agents/{handle}/claude-options` (`GET`, `PUT`, `POST …/preview`
  for the whole command with secrets hidden, `POST …/old-args`). The board and the agents have no way to do it.

### With permission checks or in bypass mode

The client asks the board before every start of Claude Code: a run, a window, the console. A person's last answer there counts,
and the client says it on the command line: `--permission-mode=manual` or `bypassPermissions`. A mode in Claude Code's settings,
in `acpMode` or in `adapters.claude-code` does not count, except the stricter `plan` and `dontAsk`: those stay for a run the board
wakes over ACP. A console opens with checks or in bypass mode; choose *plan* in its mode list.

- **With checks** when there is no answer, or the board can't be reached within 10 seconds.
- **This page** asks before *Start* and *Fresh session*. It takes *with checks* itself and opens the board for bypass mode, because
  only the board knows who you are.
- **Bypass does not start** as root on Linux or macOS, or when the agent has a `permission-mode` of its own. The sentence says which.
- **Git hooks.** Every such agent gets `core.hooksPath` in its environment (for a window through `--settings`), set to the folder
  `git-hooks` beside `client.json`. The hook refuses a push to `main` or `master`, a deletion and a forced push, and then runs the
  project's own hook. No repository and no git setting is changed. `--no-verify` gets past it.
- **Claude Code** must know the mode `manual`; if it says it doesn't, update it.

## Claude Code cloud sessions (and other containers)

[`coordboard-cloud.sh`](deploy/cloud-session/coordboard-cloud.sh) does everything a Claude Code cloud session (or any
Linux container without systemd) needs: it downloads the published client, checks it, starts it, connects it and keeps
it running. It needs no copy of this repository and no .NET SDK, and it builds nothing unless you tell it to
(see `--from-source`). Every step checks what is already done, so it is safe to run again.

**Not on your own computer.** There a second client could end up beside the installed one, or replace its sign-in. So the
script stops before it downloads anything on Windows (also in Git Bash), on a Mac, and on a Linux computer where another
coordboard-client runs or is a systemd service, and names the page for a normal computer,
[coordboard.com/setup-guide](https://coordboard.com/setup-guide). A machine that this script set up is never refused.

In a new cloud session choose a cloud environment, not your own computer, and *No repository*. A repository that is open in
the session has nothing to do with the set-up: the agent works in `~/projects`.

```bash
curl -fsSLO https://github.com/amro93/coordboard-client/releases/latest/download/coordboard-cloud.sh
bash coordboard-cloud.sh up --project KEY                        # download + start, then show a short code
~/.local/bin/coordboard-cloud.sh signin --wait                   # wait for the approval, then name the agent
~/.local/bin/coordboard-cloud.sh status                          # daemon, version, device, push connection
```

Releases up to 1.3.0 don't have the script as a file. Until the next one is out, take it from this repository instead:
`curl -fsSLO https://raw.githubusercontent.com/amro93/coordboard-client/main/deploy/cloud-session/coordboard-cloud.sh`

- **`up`** downloads the client of the [latest release](https://github.com/amro93/coordboard-client/releases/latest) for
  this machine (about 55 MB, the .NET runtime is inside), compares it with the release's `SHA256SUMS.txt`, starts it once
  to see that it runs here, and puts it into `~/.local/share/coordboard-client`. A download that doesn't match is not
  used, and what was installed stays. It also installs what is missing (`libsecret-tools`, `gnome-keyring`, `dbus`, and
  from npm the `@agentclientprotocol/claude-agent-acp` adapter, which needs Node.js 22+) and keeps a copy of itself in
  `~/.local/bin`. It then starts the client in its own keyring session under a **restart daemon**
  (`~/.local/bin/keep-coordboard-client.sh`, restarts it 10 s after any exit). The daemon keeps that session when the client
  ends, so the board's **Update** and **Restart client** work. A computer set up before that change says so when you press
  Update; run `update` there once. The script also adds **startup triggers** (`~/.bashrc`,
  `~/.profile` and a Claude Code `SessionStart` hook) that start the daemon whenever the container comes back. The
  keyring password is generated once into `~/.config/coordboard/keyring.pass` (mode 600); for a keyring made before, pass
  its password once as `COORDBOARD_KEYRING_PASSWORD`. `--server URL` picks another board (default
  `https://api.coordboard.com`), whose host the session's network must allow; the downloads come from `github.com` and
  `*.githubusercontent.com`.
- **When the published client can't be downloaded** (refused or not reachable, asked twice), `up` changes nothing, shows
  the answer it got and how to repair it: add this repository to the cloud session's repositories, or allow the hosts.
  Only when neither is possible, run the command it names, `up --from-source`. It asks for the published client once more
  and otherwise builds the newest release tag, never `main`, into the same folder. That takes some minutes and about
  2 GB, installs the .NET SDK in `~/.dotnet` when it is missing, and needs `dot.net`, `builds.dotnet.microsoft.com`,
  `api.nuget.org` and `registry.npmjs.org`. Such a client calls itself `1.4.1+source` in `--version`, in `status` and on the
  board, and the next `update` takes the published one as soon as it can be downloaded. A download with a wrong checksum is
  something else: the script stops and offers no build.
- **Sign-in** is a short code: open the printed link in any browser, on any device, compare the code and approve it. The
  board then makes this computer's agent, and the client gives it a work folder in `~/projects`; nothing has to be copied
  back. Only approve a code you asked for yourself.
  - At a terminal, `up` and `signin` wait until the code is approved. In an agent's shell, which shows the output only when a
    command has ended, they end as soon as the code is there: pass the link and the code on to the person, then run
    `signin --wait`. It waits up to 100 seconds and exits with 3 when nobody has approved yet; run it again to go on waiting.
    When the code ran out or was refused in the meantime, it shows a new one, says so and exits with 3 at once: pass that on.
    The client goes on by itself after the approval, also when no command runs.
  - A code is good for 10 minutes and one use. `signin` shows the same code while it is valid, and a new one after it ran
    out or was refused. A computer that is signed in and has its agent gets none, because nothing is to do. When its sign-in
    was lost, the code signs it in again and it keeps its agents.
  - Another way, without a short code: `signin --browser` prints a link for your own browser. The browser lands on
    `http://127.0.0.1:7788/callback?code=...` and says it can't connect (that is expected); give that whole address to
    `callback` within 10 minutes. A computer that has its agents keeps them; for one without, the board makes an agent. A
    client up to 1.3.0 only signs the computer in, and it can't make a code for this script: `signin` then takes this way by
    itself and says so.
- **`link <handle>`** connects an agent that is on the board's Team page already, in `~/projects/<key>-<handle>` (or
  `--folder DIR`, or `--from REPO_DIR` for a new worktree of a checkout on branch `agent/<handle>`, also in place of the empty
  folder the client made at the first sign-in). Use `--from` only for the project's own repository.
- **`update`** takes the latest release and restarts the client. If the new one doesn't answer, the one from before is put
  back and runs on. The client keeps the proxy settings it ran with as long as these reach the board, so an agent may run
  `update` from its own run too, whose proxy ends with it. A client whose settings no longer
  reach the board starts again with this shell's, also when nothing newer is out. **`stop`** stops the daemon and the client.
- **`remove`** takes coordboard off the computer again. It lists what goes and what stays, and asks once (`remove --yes`
  doesn't ask, for scripts). Then it signs the computer out on the board, stops the client and deletes the client with its
  builds, settings, logs, keys and launchers, the restart daemon, the board-connect skill and this script's kept copy. From
  `~/.bashrc`, `~/.profile` and Claude Code's settings it takes only its own line and hook.
  - The agents' work folders stay, and it names them. The board connection written into them (`.mcp.json`) no longer works.
  - When the board can't be reached, or the person who signed in here may not remove computers, it says where to do it on
    the board: page **Devices**, **Revoke**. A client older than this command can't sign the computer out either.
  - A keyring that holds passwords of other programs stays, with the file that has its password; the client's keys go.
  - Node.js packages, system packages and a .NET SDK stay, because other programs may use them. The agents stay on the Team page.
  - An agent that the client started can't run it. A client that was installed another way is left alone. When there is
    nothing of the script's, it says so. The kept copy is gone afterwards: to run it once more, download the script again.

**Auto mode.** The client runs as root in a cloud session, and there Claude Code refuses bypass mode. Instead an agent can start
in Claude Code's Auto mode, only after a yes of its own on the board; an earlier yes to bypass mode never counts for it.

- Nobody is asked: a second model judges each command, and the client refuses what would still become a question.
- Claude Code's file tools read and write only in the agent's folder. **Shell commands can leave it** and reach everything in the
  container, also the sign-ins there. Keep no other passwords or keys in it. Your own computer can't be reached from there.
- The git hooks that refuse a push to `main` are needed for it, and Claude Code 2.1.319 or later.
- Where it can't be used, the agent starts with permission checks and the client's log says why. The client uses it only where
  `up` ran in a Claude cloud session, never on another computer.
- A yes reaches a console session that is open already with its next prompt or wake (CB-4403): the client ends the session between two turns and
  opens it again with its conversation. Commands the agent had started in the background end with it, and the agent is told so. A
  turn that is running goes on with permission checks until it ends. Stop while it is opened again gives the prompt back on the
  page, with *Send again*; the session stays open for the next one (CB-4520).
- The way back: *with permission checks* on the board or on the client's page.

**Staying online.** A cloud session's container stops when the session is idle, and the client with it; the startup
triggers bring it back when the session resumes. `coordboard-cloud.sh keepalive` writes a heartbeat (with the machine's
uptime, so a restart shows) to `~/.local/share/coordboard/heartbeat.log` for about two hours: start it as a background
task of the session to keep the session busy while it runs. Each line says whether the client reaches the board
(`board=reached`, `cut-off` or `away`). `cut-off` means that the client's proxy settings no longer lead there but this
session's do: after three such lines the client is restarted with the session's. For an agent that is always online, run the client on a
machine that stays up (systemd: see the board's client guide).

## Layout

| Path | |
|---|---|
| `src/Client/Coordboard.Client` | the client (.NET tool `coordboard-client`) |
| `clients/local` | the local page (React, Vite) |
| `deploy/skills` | the board-connect skill the client installs into agent apps |
| `deploy/launchers` | the `coordboard` / `cb` launchers copied into release zips |
| `python` | the Python client port (skeleton, CB-875) |

## License

[MIT](LICENSE)
