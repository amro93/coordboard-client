# Install notes: building and running on headless Linux

The how-to is [connecting.md](connecting.md); these are the notes from the first run that produced it.

A first-time build of `coordboard-client` from source, done by Claude Code in a cloud container
(Ubuntu 24.04, x64, root user, no desktop, restricted outbound network), following the README's **Build** section.
Date: 2026-12-19, commit `3556ebb`.

## Result

| Step | Outcome |
|---|---|
| `clients/local`: `npm ci && npm run build` | OK (Node 22). One warning: the main chunk is 925 kB, over Vite's 500 kB limit. |
| `dotnet pack src/Client/Coordboard.Client -c Release -o artifacts` | OK with SDK 11.0.101 |
| `dotnet tool install -g coordboard-client --add-source artifacts` | OK, `coordboard-client 10.0.0` |
| `dotnet test src/Tests/Coord.Client.Tests` | 1090 passed, 25 failed, 15 skipped (see below) |
| Run `coordboard-client` | OK after the keyring workaround: local page `http://127.0.0.1:7788` returns 200 |
| `connect --project CB` | Works after the sign-in scope fix (#5): device enrolled and approved |
| `link claude-cloud-1 --app claude` | Works; with `acp: claude-agent-acp` a board message wakes the agent over ACP |

## Snags, in the order hit

1. **Release zips could not be fetched.** The sandbox blocked GitHub release downloads, so I built from source.
   On a normal machine the README's **Download** section is the shorter way.
2. **.NET 11 SDK is not in apt.** `global.json` pins `11.0.100`, and three projects target `net11.0`.
   Ubuntu 24.04 and `packages.microsoft.com` offer only .NET 8 and 10. What worked:
   ```bash
   curl -sSfL https://dot.net/v1/dotnet-install.sh -o dotnet-install.sh
   bash dotnet-install.sh --channel 11.0 --install-dir ~/.dotnet
   ```
   Hosts needed: `dot.net` and `builds.dotnet.microsoft.com`. The script also tries `ci.dot.net` and `aka.ms`,
   but it succeeds without them.
3. **The installed tool would not start: "You must install .NET to run this application".** With a user-local SDK,
   the tool's apphost can't find the runtime. Fix: `export DOTNET_ROOT=~/.dotnet`.
   The README could say so next to `dotnet tool install`.
4. **Startup crashes when `secret-tool` is missing.** `LocalAdmin.LoadOrCreateAsync` →
   `SecretToolCredentialStore` throws `Win32Exception: ... 'secret-tool' ... No such file or directory`, with an unhandled stack trace,
   even for `--help`. Fix: `apt-get install libsecret-tools`.
5. **Then it crashes with no D-Bus session: `secret-tool: Cannot autolaunch D-Bus without X11 $DISPLAY`.**
   Servers, containers and SSH sessions have no Secret Service. Workaround used:
   ```bash
   apt-get install -y gnome-keyring dbus
   dbus-run-session -- sh -c 'echo -n <pw> | gnome-keyring-daemon --unlock --components=secrets >/dev/null; exec coordboard-client'
   ```
   This keyring lives only as long as that process, so stored tokens are lost when the client stops.

6. **Browser sign-in failed: `invalid_request` / ID2051, "not allowed to use the specified scope".** The client asks for
   `openid profile offline_access coord.*`. For `client_id=coordboard-client`, the board's authorize endpoint returns 400 for
   `coord.*`, `coord.read` and `coord.client coord.read`, and accepts only `coord.client` (or no coord scope at all).
   Fix (#5): `SignInService.Scopes` now asks for `coord.client`. Agent tokens (`AgentTokenSource`, `coord.*`) are still
   accepted: a linked agent lists all 146 board tools.
7. **Sign-in on a machine with no browser of its own.** The redirect goes to `http://127.0.0.1:7788/callback`, so a sign-in
   done in another machine's browser lands on that machine, not this one. Workaround: copy the callback URL from the
   browser and send it to the client (`curl '<url>'`). The client forgets a pending sign-in after 10 minutes.
8. **An expired sign-in attempt gets a misleading error page.** It says "Unknown or expired sign-in attempt", but then
   lists a mistyped project key, a wrong tenant or missing access as likely causes. A timeout should just say "start again".
9. **`POST /api/local/signin` returns 500 without a desktop browser.** It seems to fail on `IBrowserLauncher.Open`
   (inferred, not traced); it could still return `authorizeUrl` for the person to open.

## Suggestions

- **`--help` should not touch the credential store.** Today `ClientApp.Build` runs `LocalAdmin.LoadOrCreateAsync`
  before arguments are handled. As a result, `coordboard-client --help` starts the server instead of printing usage,
  and crashes when there's no keyring.
- **Fail with a readable message, not a stack trace,** when `secret-tool` or a Secret Service is missing. Say what to
  install, or offer a fallback (for example a `0600` file under `~/.config/coordboard`, opt-in with a flag or
  environment variable) for headless agent hosts, which are a natural place to run this client.
- **README:** list the Linux runtime prerequisites (`libsecret-tools`, a running Secret Service) and `DOTNET_ROOT`
  for user-local SDK installs.
- **Local page bundle:** consider code-splitting (Vite's chunk-size warning).

## Test failures (25)

Run before `secret-tool` was installed, as root, with no agent CLIs (Claude Code, Kilo, Codex) on `PATH`.
Most look environment-dependent, but I didn't investigate them one by one:

- `DoctorTests` (9), `AppRestartTests` (6), `ClientReportTests` (4): assertions about detected apps, sessions,
  branches and CLI discovery
- `KiloSessionPusherTests`: `secret-tool` not found (snag 4)
- `MergeWorkerTests`: expects `GIT_CONFIG_VALUE_0` in the environment
- `AgentCliTests`, `CliDetectionTests`, `AttachedLimitWatcherTests`, `KiloSessionManagerTests`: one each

If the suite is meant to pass on a bare Linux box, these tests could be marked as requiring those tools, the same way
the 15 skipped tests are.
