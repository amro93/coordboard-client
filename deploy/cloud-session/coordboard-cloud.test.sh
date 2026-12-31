#!/usr/bin/env bash
# CB-3682, CB-3676, CB-3844, CB-4183, CB-4329, CB-4428: checks coordboard-cloud.sh with a stand-in release server and a stand-in client: bash deploy/cloud-session/coordboard-cloud.test.sh
# The script finds "its" client by process name, so the test runs in a process space of its own (unshare, as root): it can
# never see or stop a real client of this machine. Where that isn't possible it refuses to run.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
if [ "${CLOUD_TEST_INSIDE:-}" != 1 ]; then
  root=(); [ "$(id -u)" -eq 0 ] || root=(sudo -n)
  exec "${root[@]}" unshare --pid --fork --kill-child --mount-proc env CLOUD_TEST_INSIDE=1 PATH="$PATH" bash "$here/coordboard-cloud.test.sh"
fi
[ "$(ps -e -o pid= | wc -l)" -lt 10 ] || { echo "refused: this is no process space of its own"; exit 1; }

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
failed=0
ok() { echo "ok: $1"; }
bad() { echo "FAILED: $1"; failed=1; [ ! -f "$work/out" ] || sed 's/^/    /' "$work/out"; }
expect() { local what="$1"; shift; if "$@"; then ok "$what"; else bad "$what"; fi; }
refute() { local what="$1"; shift; if "$@"; then bad "$what"; else ok "$what"; fi; }
said() { grep -qF -- "$1" "$work/out"; }

port=17790
releases_port=17791
home="$work/home"
tools="$work/tools"
www="$work/www"
calls="$work/calls"
mkdir -p "$tools" "$www"
: > "$calls"

# --- what the machine has: the keyring tools do nothing here; git, dotnet and apt-get must not be called at all
real_git="$(command -v git)"
tool() { printf '#!/usr/bin/env bash\n%s\n' "$2" > "$tools/$1"; chmod +x "$tools/$1"; }
tool secret-tool 'exit 0'
tool gnome-keyring-daemon 'cat > /dev/null'
tool dbus-send 'case "$*" in
  *string:Locked*) echo "   variant       boolean false";;
  *string:Items*) echo "   variant       array ["; cat "$HOME/keyring-items" 2>/dev/null; echo "      ]";;
  *) echo "   boolean true";;
esac'
tool dbus-run-session 'echo session >> "$HOME/keyring-sessions"; shift; export DBUS_SESSION_BUS_ADDRESS=stand-in; exec "$@"'
tool claude-agent-acp 'exit 0'
tool claude 'exit 0'
tool node 'echo 22'
tool npm "echo npm \"\$@\" >> '$calls'"
forbid() { for forbidden in git dotnet apt-get; do tool "$forbidden" "echo $forbidden \"\$@\" >> '$calls'; exit 1"; done; }
forbid

# --- a release: a zip with a stand-in client of that version, the script, and the checksums
case "$(uname -m)" in x86_64|amd64) rid=linux-x64;; *) rid=linux-arm64;; esac
release() { # release <version> <answers|hangs|stops>
  local dir="$www/releases/download/v$1" client="$work/client-$1"
  mkdir -p "$dir" "$client"
  cat > "$client/coordboard-client" <<CLIENT
#!/bin/bash
if [ "\${1:-}" = --version ]; then echo "$1+abcdef0"; exit 0; fi
[ "\${1:-}" != connect ] || exec bash "$work/connect.sh" "\$@"
[ "\${1:-}" != link ] || { echo "\$2 in \$PWD" >> "$work/links"; exit 0; }
[ "\${1:-}" = serve ] || exit 2
if curl -s -o /dev/null "http://127.0.0.1:$port/"; then echo "Open the local UI: http://127.0.0.1:$port/auth?t=stand-in"; exit 0; fi
echo "start $1" >> "$work/starts"
[ "$2" != stops ] || exit 1
[ "$2" = answers ] || { sleep 600 & trap 'kill %1; exit' TERM; wait; }
python3 "$work/page.py" "$1" & trap 'kill %1; exit' TERM; wait
CLIENT
  : > "$client/coordboard"; : > "$client/cb"
  (cd "$client" && python3 -m zipfile -c "$dir/coordboard-client-$1-$rid.zip" coordboard-client coordboard cb)
  cp "$here/coordboard-cloud.sh" "$dir/"
  (cd "$dir" && sha256sum "coordboard-client-$1-$rid.zip" coordboard-cloud.sh > SHA256SUMS.txt)
  echo "$1" > "$www/latest"
}

# "connect" beside a running client (CB-3224): it shows the running client's code and waits; $work/board says what the board does.
cat > "$work/connect.sh" <<'CONNECT'
work="$(dirname "$0")"
echo "$*" >> "$work/connects"
echo "coordboard-client is already running on http://127.0.0.1:1."
echo "Open the local UI: http://127.0.0.1:1/auth?t=page-secret"
code() {
  [ ! -e "$work/code-given" ] || echo "The code from before is still valid:"
  touch "$work/code-given"
  printf '%s\n' "Open this URL in any browser on any device to approve this computer:" "  https://board.test/connect/verify" "Enter this code: 1111-2222-3333" \
    "Or open this link: https://board.test/connect/verify?user_code=1111-2222-3333" "Waiting for the board approval..."
}
board() { cat "$work/board"; }
[ "$(board)" != old-client ] || { echo "The project is saved in client.json; the running client picks it up. Sign in for it on the local page."; exit 0; }
[ "$(board)" != connected ] || { echo "This computer is already connected to project ACME with agent cloud-1. Nothing to do: another approval would make a second agent."; exit 0; }
code
while [ "$(board)" = asks ]; do sleep 0.2; done
sleep 0.5
case "$(board)" in
  approves) echo connected > "$work/board"; echo "Connected: project ACME, agent cloud-1 created by the board and linked to this computer."; echo "Agent app: Claude Code (as you chose).";;
  approves-again) echo connected > "$work/board"; echo "Signed in again to project ACME. This computer keeps its agents.";;
  expires) rm "$work/code-given"; echo "Device sign-in failed: The code expired before it was approved (expired_token). For a new code, open a new terminal window and run the same connect command there; the client keeps running." >&2; exit 1;;
  refuses) rm "$work/code-given"; echo "Device sign-in failed: The sign-in was denied in the browser (access_denied). For a new code, open a new terminal window and run the same connect command there; the client keeps running." >&2; exit 1;;
esac
CONNECT

# The client's local page: settings, set-up state and sign-in, kept in a file as the client keeps client.json.
cat > "$work/page.py" <<PAGE
import http.server, json, os, sys
conf = os.path.expanduser("~/.config/coordboard/client.json")
def read(): return json.load(open(conf)) if os.path.exists(conf) else {"port": $port}
class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def answer(self, code, body=None):
        self.send_response(code); self.end_headers()
        if body is not None: self.wfile.write(json.dumps(body).encode())
    def do_GET(self):
        c = read()
        if self.path == "/api/local/settings": return self.answer(200, {"server": c.get("server"), "project": c.get("project"), "port": $port})
        if self.path == "/api/local/setup": return self.answer(200, {"deviceStatus": open("$work/device").read().strip()})
        self.answer(200, {})
    def do_PUT(self):
        c = read(); c.update(json.loads(self.rfile.read(int(self.headers["Content-Length"])))); json.dump(c, open(conf, "w")); self.send_response(204); self.end_headers()
    def do_POST(self):
        if self.path == "/api/local/projects/sign-out":
            open("$work/signouts", "a").write("sign-out\n")
            return self.answer(200, json.load(open("$work/signout")))
        open("$work/signins", "a").write("signin\n")
        if open("$work/board").read().strip() == "connected":
            return self.answer(200, {"state": "connected", "lines": [{"text": "This computer is already connected to project ACME with agent cloud-1."}]})
        self.answer(200, {"authorizeUrl": "https://board.test/connect/authorize?x=1"})
http.server.ThreadingHTTPServer.allow_reuse_address = True
http.server.ThreadingHTTPServer(("127.0.0.1", $port), H).serve_forever()
PAGE

cat > "$work/releases.py" <<RELEASES
import http.server, os
class H(http.server.SimpleHTTPRequestHandler):
    def log_message(self, *a): pass
    # $work/refuse holds what the server refuses with 403, as a cloud session does for a repository it doesn't have: a pattern.
    def latest(self):
        import re
        refuse = open("$work/refuse").read().strip()
        if refuse and re.search(refuse, self.path):
            self.send_response(403); self.end_headers(); self.wfile.write(b'{"message":"GitHub access to this repository is not enabled for this session."}'); return True
        version = "v" + open("$www/latest").read().strip()
        if self.path == "/releases/latest": to = "tag/" + version
        elif self.path.startswith("/releases/latest/download/"): to = "download/" + version + "/" + self.path.rsplit("/", 1)[1]
        else: return False
        self.send_response(302); self.send_header("Location", "http://127.0.0.1:$releases_port/releases/" + to); self.end_headers(); return True
    def do_HEAD(self): self.latest() or super().do_HEAD()
    def do_GET(self):
        open("$work/downloads", "a").write(self.path + "\n"); self.latest() or super().do_GET()
os.chdir("$www")
http.server.ThreadingHTTPServer(("127.0.0.1", $releases_port), H).serve_forever()
RELEASES
: > "$work/refuse"
python3 "$work/releases.py" &
for _ in $(seq 50); do curl -s -o /dev/null "http://127.0.0.1:$releases_port/" && break; sleep 0.1; done

cloud() { # cloud <script> <arguments>: like a person's shell in the cloud session
  : > "$work/downloads"; : > "$work/starts"
  local script="$1"; shift
  env -i HOME="$home" PATH="$tools:/usr/local/bin:/usr/bin:/bin" ${net:+http_proxy="$net" no_proxy=127.0.0.1} COORDBOARD_CLIENT_REPO="http://127.0.0.1:$releases_port" \
    COORDBOARD_KEEPALIVE_SECONDS=0.2 COORDBOARD_RETRY_SECONDS=0 COORDBOARD_START_SECONDS=5 COORDBOARD_WAIT_SECONDS="${waits:-3}" bash "$script" "$@" > "$work/out" 2>&1 < "${typed:-/dev/null}"
}
# The same at a terminal, as a person sees it.
cloud_at_terminal() {
  local command; printf -v command '%q ' env -i HOME="$home" PATH="$tools:/usr/local/bin:/usr/bin:/bin" no_proxy=127.0.0.1 bash "$@"
  script -qec "$command" /dev/null > "$work/out" 2>&1 < /dev/null
}
fresh() {
  pkill -f keep-coordboard-client.sh || true; pkill -x coordboard-clie || true; sleep 1
  rm -rf "$home"; mkdir -p "$home/.config/coordboard"; printf '{"port": %s}' "$port" > "$home/.config/coordboard/client.json"
  echo "not enrolled" > "$work/device"; : > "$work/signins"; : > "$work/connects"; echo asks > "$work/board"; rm -f "$work/code-given"
}
installed="$home/.local/share/coordboard-client"
kept="$home/.local/bin/coordboard-cloud.sh"
version() { "$installed/coordboard-client" --version 2>/dev/null || echo none; }
running() { pgrep -x coordboard-clie > /dev/null; }
no_connect_left() { ! pgrep -f "$work/connect.sh" > /dev/null; }

# The server's health check must not leave the machine.
board="http://127.0.0.1:$releases_port"

# --- CB-4329: a person's own computer: it stops before it downloads or changes anything, and says where to go instead
release 1.2.1 answers
stopped() { # stopped <what it is called> <script> <arguments>
  local what="$1"; shift
  refute "$what: $2 stops" cloud "$@"
  expect "$what: it says what the script is for" said "only for a Claude Code cloud session (claude.ai/code) or a Linux container, and this is $what:"
  expect "$what: it names the normal install page" said "https://coordboard.com/setup-guide"
  expect "$what: in one line" test "$(wc -l < "$work/out")" = 1
  expect "$what: nothing is downloaded" test ! -s "$work/downloads"
  expect "$what: nothing is put there" test ! -e "$home/.local"
  expect "$what: no package is installed" test ! -s "$calls"
}
fresh
for system in MINGW64_NT-10.0-26100 MSYS_NT-10.0-26100 CYGWIN_NT-10.0-26100 Darwin; do
  tool uname "[ \"\$*\" != -s ] || { echo $system; exit; }; exec $(command -v uname) \"\$@\""
  case "$system" in Darwin) name="a Mac";; *) name=Windows;; esac
  stopped "$name" "$here/coordboard-cloud.sh" up --server "$board" --project acme
done
rm "$tools/uname"
mkdir -p "$work/own"
printf '#!/bin/bash\nsleep 600 & trap "kill %%1; exit" TERM; wait\n' > "$work/own/coordboard-client"; chmod +x "$work/own/coordboard-client"
env HOME="$home" "$work/own/coordboard-client" serve > /dev/null 2>&1 < /dev/null &
own=$!
sleep 1
stopped "a computer where another coordboard-client runs" "$here/coordboard-cloud.sh" up --server "$board" --project acme
stopped "a computer where another coordboard-client runs" "$here/coordboard-cloud.sh" update
expect "the computer's own client runs on" kill -0 "$own"
kill "$own"
fresh
mkdir -p "$home/.config/systemd/user"
printf '[Service]\nExecStart=%%h/.local/bin/keep-coordboard-client.sh\n' > "$home/.config/systemd/user/coordboard-client.service"
stopped "a computer whose coordboard-client is a systemd service" "$here/coordboard-cloud.sh" up --server "$board" --project acme

# --- an empty machine: a container without the Claude cloud's variables ("cloud" passes none on)
fresh
expect "an empty machine: up ends well" cloud "$here/coordboard-cloud.sh" up --server "$board" --project acme
expect "the published client is installed" test "$(version)" = "1.2.1+abcdef0"
expect "and runs" running
expect "it says version, size and time" grep -qE 'Installed coordboard-client 1\.2\.1: [0-9]+ MB, checksum ok, [0-9]+ s' "$work/out"
expect "it shows the short code" said "Enter this code: 1111-2222-3333"
expect "and the link to the approval page" said "https://board.test/connect/verify?user_code=1111-2222-3333"
expect "and how to go on" said "signin --wait"
expect "it says to approve only a code one asked for" said "Only approve a code you asked for yourself"
refute "no address of this machine to open or to copy" grep -qE 'authorize|127\.0\.0\.1|callback' "$work/out"
refute "the local page's secret is not shown" said page-secret
expect "the code is asked of the running client, for Claude Code" grep -qx "connect --server $board --project ACME --app claude" "$work/connects"
expect "the browser way is not started" test ! -s "$work/signins"
expect "no connect is left running" no_connect_left
refute "the code is in no file" grep -rqF 1111-2222-3333 "$home"
expect "board and project are saved" grep -q '"project": "ACME"' "$home/.config/coordboard/client.json"
expect "no repository, no SDK, no package system" test ! -s "$calls"
expect "only the release's files are downloaded" test "$(grep -vc -E '^/(releases/|health$)' "$work/downloads")" = 0
expect "the script is kept for later" test -x "$kept"

# --- the approval
rc=0; cloud "$kept" signin --wait || rc=$?
expect "not approved yet: it stops waiting by itself and says so (exit 3)" test "$rc" = 3
expect "with the same code, not a second one" said "The code from before is still valid"
expect "in plain words" said "Not approved yet"
expect "nothing is left running" no_connect_left
(sleep 1; echo approves > "$work/board") &
waits=20
expect "approved while it waits: it ends well" cloud "$kept" signin --wait
waits=
expect "it names the agent the board made" said "agent cloud-1 created by the board"
expect "and says that nothing is left to do" said "Ready: cloud-1"
expect "again: no new code, no second agent" cloud "$kept" signin
expect "it says so" said "already connected to project ACME with agent cloud-1"
refute "and shows no code" said "Enter this code"

# --- a code that ends without a yes
echo asks > "$work/board"; rm -f "$work/code-given"
expect "a new sign-in shows its code" cloud "$kept" signin
(sleep 1; echo expires > "$work/board") &
waits=20; rc=0; cloud "$kept" signin --wait || rc=$?; waits=
expect "an expired code ends with an error" test "$rc" = 1
expect "it says so" said "The code expired before it was approved"
expect "and names the command for a new one" said "For a new code, run: "
refute "not a second window" said "new terminal window"
echo asks > "$work/board"
cloud "$kept" signin || bad "a code to refuse"
(sleep 1; echo refuses > "$work/board") &
waits=20; rc=0; cloud "$kept" signin --wait || rc=$?; waits=
expect "a refused code ends with an error" test "$rc" = 1
expect "it says that too" said "The sign-in was denied"

# --- a code that ended while no command ran: the client makes another one, and that is said
echo asks > "$work/board"
cloud "$kept" signin || bad "a code that ends between two commands"
rm "$work/code-given" # it ran out, or was refused
waits=20; rc=0; before=$(date +%s); cloud "$kept" signin --wait || rc=$?; waits=
expect "the next --wait ends (exit 3)" test "$rc" = 3
expect "at once, without waiting on a code nobody was shown" test "$(( $(date +%s) - before ))" -lt 10
expect "it shows the new code" said "Enter this code: 1111-2222-3333"
expect "and says that the old one is no longer good" said "One that was shown before is no longer good"
refute "not that the code above stays valid" said "stays valid"
(sleep 1; echo approves > "$work/board") &
waits=20
expect "the --wait after it waits for the new code" cloud "$kept" signin --wait
waits=
expect "and names the agent" said "Ready: cloud-1"

# --- a person at a terminal: one command waits to the end
if command -v script > /dev/null; then
  echo asks > "$work/board"; rm -f "$work/code-given"
  (sleep 1; echo approves > "$work/board") &
  expect "at a terminal, signin waits for the approval" cloud_at_terminal "$kept" signin
  expect "and names the agent" said "Ready: cloud-1"
fi

# --- the browser way, only when asked for or when the client is too old for a code
echo asks > "$work/board"; : > "$work/signins"; : > "$work/connects"
expect "signin --browser" cloud "$kept" signin --browser
expect "gives the browser's link" said "https://board.test/connect/authorize?x=1"
expect "and says what to do with the address" said "callback"
expect "and asks for no code" test ! -s "$work/connects"
echo old-client > "$work/board"
expect "a client that can't make a code yet: signin goes on" cloud "$kept" signin
expect "with the browser way" said "https://board.test/connect/authorize?x=1"
expect "and says why" said "can't make a short code yet"
refute "an unknown option is refused" cloud "$kept" signin --quick

# --- again
echo connected > "$work/board"
echo approved > "$work/device"; : > "$work/signins"; : > "$work/connects"
expect "again on a signed-in machine: up ends well" cloud "$kept" up --server "$board" --project ACME
refute "nothing big is downloaded" grep -q '\.zip' "$work/downloads"
expect "the client is not restarted" test ! -s "$work/starts"
expect "no new sign-in" test ! -s "$work/signins"
refute "and no code" said "Enter this code"
expect "and it names the agent the computer has" said "Ready: cloud-1"
expect "signin --browser on a signed-in machine ends well" cloud "$kept" signin --browser
expect "and says that nothing is to do" said "Signed in already. This computer is already connected to project ACME with agent cloud-1."
refute "and gives no link" said "connect/authorize"
echo asks > "$work/board"; rm -f "$work/code-given"
expect "a lost sign-in on a machine with its agent: signin gives a code" cloud "$kept" signin
(sleep 1; echo approves-again > "$work/board") &
waits=20
expect "and signin --wait ends well after the approval" cloud "$kept" signin --wait
waits=
expect "and says that the agents are kept" said "Ready: signed in again"
refute "not that there is no agent" said "no agent yet"
refute "it offers no repository to link" said "--from"
refute "another project is refused" cloud "$kept" up --server "$board" --project OTHER
expect "and the first one stays" grep -q '"project": "ACME"' "$home/.config/coordboard/client.json"

# --- update
release 1.3.0 answers
expect "update ends well" cloud "$kept" update
expect "the new client is installed" test "$(version)" = "1.3.0+abcdef0"
expect "and was started" grep -qx 'start 1.3.0' "$work/starts"
expect "the one from before is gone" test ! -e "$installed.previous"

# --- CB-4183: the client ends for an update from the board: its helper starts the next one, in the same keyring session
# The helper as the daemon sees it: a process with the client's name and the argument update-apply.
printf '#!/bin/bash\nsleep 3\nexec "%s" serve\n' "$installed/coordboard-client" > "$work/coordboard-client"; chmod +x "$work/coordboard-client"
sessions() { grep -c session "$home/keyring-sessions"; }
before="$(sessions)"; : > "$work/starts"
env HOME="$home" setsid "$work/coordboard-client" update-apply > /dev/null 2>&1 < /dev/null &
sleep 1; pkill -f "$installed/coordboard-client serve" || true
sleep 14
expect "the helper's client is the only one that was started" test "$(grep -c start "$work/starts")" = 1
expect "and runs" running
expect "in the keyring session from before" test "$(sessions)" = "$before"
pkill -x coordboard-clie || true
sleep 13
expect "when it ends, the daemon starts the next one" running
expect "in that session too" test "$(sessions)" = "$before"
expect "stop ends well" cloud "$kept" stop
refute "no client is left" running
refute "and no daemon" pgrep -f keep-coordboard-client.sh
expect "up starts it again" cloud "$kept" up

# --- a second client of the same user beside it, with a client.json of its own: it is never taken for this one
mkdir -p "$work/other"
printf '#!/bin/bash\nsleep 600 & trap "kill %%1; exit" TERM; wait\n' > "$work/other/coordboard-client"; chmod +x "$work/other/coordboard-client"
env HOME="$home" "$work/other/coordboard-client" serve --config "$work/other/client.json" > /dev/null 2>&1 < /dev/null &
second=$!
env HOME="$work/other" "$work/other/coordboard-client" serve > /dev/null 2>&1 < /dev/null &
third=$!
sleep 1; : > "$work/starts"
pkill -f "$installed/coordboard-client serve" || true
sleep 13
expect "the client ends beside two others: the daemon starts it again" grep -q start "$work/starts"
expect "stop ends well beside them" cloud "$kept" stop
refute "it ends this client" pgrep -f "$installed/coordboard-client serve"
expect "and leaves the one with its own --config" kill -0 "$second"
expect "and the one with its own home folder" kill -0 "$third"
expect "up beside them" cloud "$kept" up
kill "$second" "$third"

# --- a damaged download
release 1.4.0 answers
printf 'x' >> "$www/releases/download/v1.4.0/coordboard-client-1.4.0-$rid.zip"
refute "a damaged download stops the update" cloud "$kept" update
expect "it says why" said "is damaged or was changed on the way"
expect "the client stays" test "$(version)" = "1.3.0+abcdef0"
expect "and runs on, without a restart" test ! -s "$work/starts"
fresh
refute "a damaged download on an empty machine stops" cloud "$here/coordboard-cloud.sh" up --server "$board" --project ACME
expect "and installs nothing" test ! -e "$installed"

# --- a client that starts but never answers
release 1.3.0 answers
fresh
cloud "$here/coordboard-cloud.sh" up --server "$board" --project ACME || bad "set-up for the rollback"
release 1.5.0 hangs
refute "a new client that never answers fails the update" cloud "$kept" update
expect "it says so and names the version that runs" said "1.3.0 was put back and runs"
expect "the one from before is back" test "$(version)" = "1.3.0+abcdef0"
expect "and answers" curl -s -o /dev/null "http://127.0.0.1:$port/"

# --- a build of the board after the release is never replaced by an older one
release 1.2.1 answers
expect "update with an older release ends well" cloud "$kept" update
expect "the newer client is kept" test "$(version)" = "1.3.0+abcdef0"

# --- a folder that is not ours
fresh
mkdir -p "$installed"; echo mine > "$installed/notes.txt"
refute "a folder with something else is left alone" cloud "$here/coordboard-cloud.sh" up --server "$board" --project ACME
expect "with its files" test "$(cat "$installed/notes.txt")" = mine
expect "still no git, dotnet or apt-get in any run" test ! -s "$calls"

# --- CB-3844: a cloud session without the client's repository: only the page that names the newest version is refused
fresh
release 1.4.1 answers
echo '^/releases/latest$' > "$work/refuse"
expect "the page of the newest version is refused: up still ends well" cloud "$here/coordboard-cloud.sh" up --server "$board" --project ACME
expect "with the published client" test "$(version)" = "1.4.1+abcdef0"
expect "its checksum checked" said "checksum ok"
printf 'x' >> "$www/releases/download/v1.4.1/coordboard-client-1.4.1-$rid.zip"
fresh
refute "a damaged download stops there too" cloud "$here/coordboard-cloud.sh" up --server "$board" --project ACME
refute "and offers no build" said "--from-source"
refute "a damaged download stops --from-source as well" cloud "$here/coordboard-cloud.sh" up --from-source --server "$board" --project ACME
expect "it says why" said "is damaged or was changed on the way"
expect "nothing is installed" test ! -e "$installed"
expect "and nothing was cloned or built" test ! -s "$calls"

# --- every file of the release is refused
release 1.4.1 answers
echo '^/releases/' > "$work/refuse"
fresh
refute "all files refused: up stops" cloud "$here/coordboard-cloud.sh" up --server "$board" --project ACME
expect "it says that nothing was changed" said "Nothing was changed."
expect "and what the server answered" said "HTTP 403 {\"message\":\"GitHub access to this repository is not enabled"
expect "it asked twice" test "$(grep -c SHA256SUMS "$work/downloads")" = 2
expect "it says how to repair it" said "to the session's repositories"
expect "and names one command, with the options given" said "up --from-source --server $board --project ACME"
expect "nothing is installed" test ! -e "$installed"
expect "and nothing was cloned or built" test ! -s "$calls"
echo '\.zip$' > "$work/refuse"
refute "only the client itself refused: up stops too" cloud "$here/coordboard-cloud.sh" up --server "$board" --project ACME
expect "with the same way out" said "up --from-source"
rm "$www/releases/download/v1.4.1/coordboard-client-1.4.1-$rid.zip"; : > "$work/refuse"
refute "a release without the file is not a refusal" cloud "$here/coordboard-cloud.sh" up --server "$board" --project ACME
expect "it says to wait" said "wait a moment and run this again"
refute "and offers no build" said "--from-source"

# --- built from source: the stand-ins for git, npm and dotnet write down what they are asked
release 1.4.1 answers
echo '^/releases/' > "$work/refuse"
tool git "echo git \"\$@\" >> '$calls'
case \"\$1\" in
  ls-remote) printf 'a\\trefs/tags/%s\\n' v1.4.1 v1.10.0-rc.1 v1.3.0 v1.4.0;;
  *) for last; do :; done; mkdir -p \"\$last/clients/local\"; echo '{ \"sdk\": { \"version\": \"11.0.100\" } }' > \"\$last/global.json\";;
esac"
tool dotnet "[ \"\$1\" != --list-sdks ] || { echo '11.0.101 [/sdk]'; exit 0; }
echo dotnet \"\$@\" >> '$calls'
while [ \"\$1\" != -o ]; do shift; done
mkdir -p \"\$2\"; sed 's/+abcdef0/+source/' '$work/client-1.4.1/coordboard-client' > \"\$2/coordboard-client\"; chmod +x \"\$2/coordboard-client\""
expect "up --from-source ends well" cloud "$here/coordboard-cloud.sh" up --from-source --server "$board" --project ACME
expect "the client says that it was built from source" test "$(version)" = "1.4.1+source"
expect "and so does the script" said "built from source (v1.4.1), not the published client"
expect "it runs" running
expect "it is the newest release tag, never main or a trial" grep -q 'clone .*--branch v1.4.1 ' "$calls"
expect "the version is the release's" grep -q -- '-p:Version=1.4.1 -p:SourceRevisionId=source' "$calls"
expect "status says it too" cloud "$kept" status
expect "in words" said "built here from source"
: > "$calls"
expect "again: nothing is built a second time" cloud "$kept" up --from-source --server "$board" --project ACME
refute "not even cloned" grep -qE 'clone|publish' "$calls"
refute "still refused: update stops" cloud "$kept" update
expect "and the client stays" test "$(version)" = "1.4.1+source"
: > "$work/refuse"
expect "the files can be had again: update ends well" cloud "$kept" update
expect "and takes the published client of the same version" test "$(version)" = "1.4.1+abcdef0"
fresh; : > "$calls"
expect "--from-source while the files can be had" cloud "$here/coordboard-cloud.sh" up --from-source --server "$board" --project ACME
expect "takes the published client" test "$(version)" = "1.4.1+abcdef0"
expect "and builds nothing" test ! -s "$calls"

# --- the network settings: an agent's own run has a proxy that ends with the run. This board is reached through a proxy only.
cat > "$work/proxy.py" <<'PROXY'
import http.server, sys
class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_GET(self): self.send_response(200); self.end_headers()
http.server.ThreadingHTTPServer.allow_reuse_address = True
http.server.ThreadingHTTPServer(("127.0.0.1", int(sys.argv[1])), H).serve_forever()
PROXY
session=http://127.0.0.1:17792
run=http://127.0.0.1:17793
proxy_up() { python3 "$work/proxy.py" "${1##*:}" & for _ in $(seq 50); do curl -s -o /dev/null "$1/" && break; sleep 0.1; done; }
proxy_down() { pkill -f "$work/proxy.py ${1##*:}" || true; sleep 0.3; }
client_uses() { tr '\0' '\n' < "/proc/$(pgrep -x coordboard-clie | head -1)/environ" | grep -qx "http_proxy=$1"; }
connected_with() { # connected_with <proxy> [board]: a client that was started from a shell with that proxy, or without any ("")
  fresh; release 1.4.1 answers
  printf '{"port": %s, "server": "%s", "project": "ACME"}' "$port" "${2:-http://board.test}" > "$home/.config/coordboard/client.json"
  net="$1" cloud "$here/coordboard-cloud.sh" up || bad "set-up with $1"
}
proxy_up "$session"; proxy_up "$run"
connected_with "$session"
release 1.4.2 answers
net="$run" expect "an agent's run updates the client" cloud "$kept" update
expect "the new client is there" test "$(version)" = "1.4.2+abcdef0"
expect "with the network settings it had, not those of the run" client_uses "$session"
release 1.4.3 hangs
net="$run" refute "an agent's run updates to a client that never answers" cloud "$kept" update
expect "the one that was put back has its network settings too" client_uses "$session"

connected_with "" "http://127.0.0.1:$releases_port" # a board that needs no proxy
release 1.4.2 stops
net="$run" refute "an agent's run updates a client without a proxy to one that stops at once" cloud "$kept" update
expect "the one that was put back runs" test -n "$(pgrep -x coordboard-clie)"
refute "without the proxy of the run" client_uses "$run"

connected_with "$run"; proxy_down "$run"
release 1.4.2 answers
net="$session" expect "a client that is cut off is updated from the session" cloud "$kept" update
expect "and gets the session's settings" client_uses "$session"

proxy_up "$run"; connected_with "$run"; before="$(pgrep -x coordboard-clie | head -1)"
net="$session" expect "set-up again with a connected client" cloud "$kept" up
expect "does not restart it" test "$(pgrep -x coordboard-clie | head -1)" = "$before"
proxy_down "$run"
net="$session" expect "set-up again with a client that is cut off" cloud "$kept" up
expect "says so" grep -q 'no longer lead to the board' "$work/out"
expect "and starts it again with the session's settings" client_uses "$session"

proxy_up "$run"; connected_with "$run"; before="$(pgrep -x coordboard-clie | head -1)"
net="$session" expect "keepalive with a connected client" cloud "$kept" keepalive 2
expect "leaves it alone" test "$(pgrep -x coordboard-clie | head -1)" = "$before"
expect "and says that it reaches the board" grep -q 'client=up board=reached' "$home/.local/share/coordboard/heartbeat.log"
proxy_down "$run"; proxy_down "$session"
net="$session" expect "keepalive while the board is away" cloud "$kept" keepalive 2
expect "restarts nothing" test "$(pgrep -x coordboard-clie | head -1)" = "$before"
expect "and says so" grep -q 'client=up board=away' "$home/.local/share/coordboard/heartbeat.log"
proxy_up "$session"
net="$session" expect "keepalive with a client that is cut off" cloud "$kept" keepalive 5
expect "starts it again with the session's settings" client_uses "$session"
expect "once" test "$(grep -c 'no longer lead to the board' "$home/.local/share/coordboard/heartbeat.log")" = 1
expect "after three looks" test "$(grep -c 'board=cut-off' "$home/.local/share/coordboard/heartbeat.log")" = 3
expect "and it is connected again" bash -c "tail -1 '$home/.local/share/coordboard/heartbeat.log' | grep -q board=reached"

# --- link --from (CB-3950): the client may have made the agent's folder already
fresh
expect "a client to link with" cloud "$here/coordboard-cloud.sh" up --server "$board" --project ACME
tool git "exec '$real_git' \"\$@\""
repo="$work/repo"; folder="$home/projects/acme-cloud-1"; : > "$work/links"
"$real_git" init -q -b main "$repo"
"$real_git" -C "$repo" remote add origin https://git.test/acme.git
"$real_git" -C "$repo" -c user.name=t -c user.email=t@t commit -q --allow-empty -m first
mkdir -p "$folder"
expect "link --from with an empty folder ends well" cloud "$kept" link cloud-1 --from "$repo"
expect "the folder is a work copy of the repository" test "$("$real_git" -C "$folder" remote get-url origin 2>/dev/null)" = https://git.test/acme.git
expect "and the agent is linked there" grep -qx "cloud-1 in $folder" "$work/links"
expect "again: nothing to do, and it links" cloud "$kept" link cloud-1 --from "$repo"
mkdir -p "$home/projects/acme-cloud-2"; echo mine > "$home/projects/acme-cloud-2/notes"; : > "$work/links"
refute "a folder with somebody's files is not used" cloud "$kept" link cloud-2 --from "$repo"
expect "the message says why" said "has files and is not connected to a repository"
expect "the files stay" test "$(cat "$home/projects/acme-cloud-2/notes")" = mine
expect "and nothing was linked" test ! -s "$work/links"
# As the client makes it at the first sign-in: a repository of its own for the project, and the agent's work copy of it with the link's files.
started="$home/projects/acme"
"$real_git" init -q -b main "$started"
"$real_git" -C "$started" -c user.name=t -c user.email=t@t commit -q --allow-empty -m "coordboard: workspace created"
echo .mcp.json >> "$started/.git/info/exclude"
made() {
  local at="$home/projects/acme-$1"
  "$real_git" -C "$started" worktree add -q -b "agent/$1-home" "$at"
  echo '{}' > "$at/.mcp.json"; mkdir "$at/.claude"; echo '{"answered":true}' > "$at/.claude/settings.local.json" # git shows this one as a new file
}
origin_of() { "$real_git" -C "$home/projects/acme-$1" remote get-url origin 2>/dev/null; }
made cloud-3
expect "link --from with the folder the client made ends well" cloud "$kept" link cloud-3 --from "$repo"
expect "it is a work copy of the repository now" test "$(origin_of cloud-3)" = https://git.test/acme.git
expect "on the agent's branch" test "$("$real_git" -C "$home/projects/acme-cloud-3" branch --show-current)" = agent/cloud-3
expect "what was answered to Claude Code there is kept" grep -q answered "$home/projects/acme-cloud-3/.claude/settings.local.json"
expect "and the agent is linked there" grep -qx "cloud-3 in $home/projects/acme-cloud-3" "$work/links"
expect "nothing is left beside it" test ! -e "$home/projects/acme-cloud-3.new"
made cloud-4; echo mine > "$home/projects/acme-cloud-4/notes"; : > "$work/links"
refute "with somebody's file in it, it stays" cloud "$kept" link cloud-4 --from "$repo"
expect "the message says so" said "has files of its own"
expect "the file stays" test "$(cat "$home/projects/acme-cloud-4/notes")" = mine
expect "nothing is left beside it" test ! -e "$home/projects/acme-cloud-4.new"
expect "and nothing was linked" test ! -s "$work/links"
made cloud-5; "$real_git" -C "$home/projects/acme-cloud-5" -c user.name=t -c user.email=t@t commit -q --allow-empty -m work
refute "with a commit of the agent, it stays" cloud "$kept" link cloud-5 --from "$repo"
expect "the commit is still there" test "$("$real_git" -C "$home/projects/acme-cloud-5" log -1 --format=%s)" = work
made cloud-6; "$real_git" -C "$repo" worktree add -q -b agent/cloud-6 "$work/elsewhere"
refute "when git can't make the new one" cloud "$kept" link cloud-6 --from "$repo"
expect "the old one is as it was" test -f "$home/projects/acme-cloud-6/.mcp.json"
forbid

# --- remove (CB-4428): everything of ours goes, everything else stays byte for byte
shares="$home/.local/share"; settings="$home/.claude/settings.json"; was="$work/was"
echo no > "$work/no"; echo yes > "$work/yes"
set_up_to_remove() { # a computer with files of its own, set up, connected, with an agent that has worked
  fresh; release 1.4.1 answers; echo connected > "$work/board"; : > "$work/signouts"
  mkdir -p "$home/.claude" "$home/.local/bin" "$was"
  printf 'alias ll="ls -l"\n# no line end after this' > "$home/.bashrc"; printf 'umask 022\n' > "$home/.profile"
  printf '{"model": "opus",\n "hooks": {"SessionStart": [{"hooks": [{"type": "command", "command": "echo grüße"}]}]}}' > "$settings"
  echo mine > "$home/.local/bin/cb"
  cp "$home/.bashrc" "$home/.profile" "$settings" "$was/"
  cloud "$here/coordboard-cloud.sh" up --server "$board" --project ACME || bad "set-up to remove"
  python3 - "$home" <<'PY'
import json, sys
path = sys.argv[1] + "/.config/coordboard/client.json"; c = json.load(open(path))
c.update(deviceId="11111111-1111-1111-1111-111111111111", deviceName="cloud box", agents={"cloud-1": {"workDir": sys.argv[1] + "/projects/acme-cloud-1"}})
json.dump(c, open(path, "w"))
PY
  mkdir -p "$home/projects/acme-cloud-1" "$shares/coordboard-cb/logs" "$shares/coordboard-cb-client-abc1234" "$shares/keyrings" \
    "$home/.claude/skills/board-connect" "$home/.claude/skills/mine" "$home/.cache/keyring-ABC123"
  echo work > "$home/projects/acme-cloud-1/notes"; : > "$shares/coordboard-cb-client-abc1234/coordboard-client"
  echo coordboard-client > "$home/.claude/skills/board-connect/SKILL.md"; echo mine > "$home/.claude/skills/mine/SKILL.md"
  echo keys > "$shares/keyrings/login.keyring"; : > "$home/.cache/keyring-ABC123/control"
}
own_files_same() { cmp -s "$home/.bashrc" "$was/.bashrc" && cmp -s "$home/.profile" "$was/.profile" && cmp -s "$settings" "$was/settings.json"; }
nothing_left() { [ -z "$(find "$home" \( -iname '*coordboard*' -o -name 'keyring*' -o -name board-connect \) ! -name keyring-sessions ! -name keyring-items)" ]; }

set_up_to_remove
expect "up put our lines in" grep -q start-coordboard-client-daemon.sh "$settings"
refute "remove without an answer stops" cloud "$kept" remove
expect "it says how to go on" said "remove --yes"
typed="$work/no" expect "remove, answered no, ends well" cloud "$kept" remove
expect "it says that nothing was changed" said "Nothing was changed."
expect "the client still runs" running
expect "nothing was asked of the board" test ! -s "$work/signouts"
expect "and the files are there" test -x "$kept" -a -d "$installed" -a -f "$home/.config/coordboard/client.json"
echo '[{"project": "ACME", "done": true, "why": null}]' > "$work/signout"
typed="$work/yes" expect "remove, answered yes, ends well" cloud "$kept" remove
expect "it named the work folder before it asked" said "KEPT, with everything in it: $home/projects/acme-cloud-1"
expect "the computer is signed out on the board" said "Signed out on the board (project ACME)"
refute "no client is left" running
refute "and no daemon" pgrep -f keep-coordboard-client.sh
expect "no file of ours is left" nothing_left
expect "the person's three files are as they were" own_files_same
expect "a program of the person's with the name of a launcher stays" test "$(cat "$home/.local/bin/cb")" = mine
expect "and their own skill" test -f "$home/.claude/skills/mine/SKILL.md"
expect "the agent's work is there" test "$(cat "$home/projects/acme-cloud-1/notes")" = work
expect "again: it ends well" cloud "$here/coordboard-cloud.sh" remove
expect "and says that nothing is to remove" said "Nothing to remove"

# Claude's settings were changed since, the board can't be reached, and the keyring holds something else.
set_up_to_remove
python3 - "$settings" <<'PY'
import json, sys
s = json.load(open(sys.argv[1])); s["theme"] = "dark"; json.dump(s, open(sys.argv[1], "w"), indent=2, ensure_ascii=False)
PY
echo '         object path "/org/freedesktop/secrets/collection/login/7"' > "$home/keyring-items"
echo '[{"project": "ACME", "done": false, "why": "the board can'"'"'t be reached"}]' > "$work/signout"
expect "remove --yes asks nothing" cloud "$kept" remove --yes
expect "it says why the computer is still on the board" said "still on the board in project ACME: the board can't be reached"
expect "and where to remove it" said "page Devices, and press Revoke at \"cloud box\""
expect "a keyring with somebody else's passwords stays" test -f "$shares/keyrings/login.keyring"
expect "with the password that opens it" test -s "$home/.config/coordboard/keyring.pass"
expect "and that is said" said "other programs keep passwords in it"
expect "nothing else of the settings stays" test "$(ls -A "$home/.config/coordboard")" = keyring.pass
expect "Claude's settings lose our hook only" python3 -c '
import json, sys
s = json.load(open(sys.argv[1])); sys.exit(s != {"model": "opus", "hooks": {"SessionStart": [{"hooks": [{"type": "command", "command": "echo grüße"}]}]}, "theme": "dark"})' "$settings"
expect "again: nothing to remove" cloud "$here/coordboard-cloud.sh" remove
expect "it says so" said "Nothing to remove"

# Another client of the same user beside it, with its own settings, that runs from the folder of an update.
set_up_to_remove
install -m 755 "$work/other/coordboard-client" "$shares/coordboard-cb-client-abc1234/coordboard-client"
env HOME="$home" "$shares/coordboard-cb-client-abc1234/coordboard-client" serve --config "$work/other/client.json" > /dev/null 2>&1 < /dev/null &
second=$!; sleep 1
expect "another client runs from an update's folder" kill -0 "$second"
expect "remove beside another client ends well" cloud "$kept" remove --yes
expect "the other client runs on" kill -0 "$second"
expect "its folder stays" test -f "$shares/coordboard-cb-client-abc1234/coordboard-client"
expect "and the keyring it uses" test -f "$shares/keyrings/login.keyring"
kill "$second" || true

# An agent that the client started can't remove the client from under itself.
set_up_to_remove
mkdir -p "$work/agent"; printf '#!/bin/bash\nbash "%s" remove --yes\nexit $?\n' "$kept" > "$work/agent/coordboard-client"; chmod +x "$work/agent/coordboard-client"
from_an_agent() { env -i HOME="$home" PATH="$tools:/usr/local/bin:/usr/bin:/bin" "$work/agent/coordboard-client" serve > "$work/out" 2>&1 < /dev/null; }
refute "remove from an agent's own shell stops" from_an_agent
expect "it says why" said "this shell was started by the client"
expect "the client's files are still there" test -d "$installed" -a -x "$kept"

# A work folder inside a folder that would go: it stops before anything.
sed -i "s|$home/projects/acme-cloud-1|$home/.config/coordboard/work|" "$home/.config/coordboard/client.json"; mkdir "$home/.config/coordboard/work"
refute "a work folder inside the settings folder stops it" cloud "$kept" remove --yes
expect "it names the folder" said "$home/.config/coordboard/work"
expect "and the client runs on" running

# A client that this script did not set up is not its to remove.
fresh
mkdir -p "$installed"; echo theirs > "$installed/coordboard-client"
expect "a client installed another way: remove ends well" cloud "$here/coordboard-cloud.sh" remove --yes
expect "with nothing to remove" said "Nothing to remove"
expect "and it stays" test "$(cat "$installed/coordboard-client")" = theirs

[ "$failed" = 0 ] && echo "all checks passed" || { echo "some checks FAILED"; exit 1; }
