#!/usr/bin/env bash
# CB-3682: checks coordboard-cloud.sh with a stand-in release server and a stand-in client: bash deploy/cloud-session/coordboard-cloud.test.sh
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
tool() { printf '#!/usr/bin/env bash\n%s\n' "$2" > "$tools/$1"; chmod +x "$tools/$1"; }
tool secret-tool 'exit 0'
tool gnome-keyring-daemon 'cat > /dev/null'
tool dbus-run-session 'shift; export DBUS_SESSION_BUS_ADDRESS=stand-in; exec "$@"'
tool claude-agent-acp 'exit 0'
tool claude 'exit 0'
tool node 'echo 22'
tool npm "echo npm \"\$@\" >> '$calls'"
for forbidden in git dotnet apt-get; do tool "$forbidden" "echo $forbidden \"\$@\" >> '$calls'; exit 1"; done

# --- a release: a zip with a stand-in client of that version, the script, and the checksums
case "$(uname -m)" in x86_64|amd64) rid=linux-x64;; *) rid=linux-arm64;; esac
release() { # release <version> <answers|hangs>
  local dir="$www/releases/download/v$1" client="$work/client-$1"
  mkdir -p "$dir" "$client"
  cat > "$client/coordboard-client" <<CLIENT
#!/bin/bash
if [ "\${1:-}" = --version ]; then echo "$1+abcdef0"; exit 0; fi
[ "\${1:-}" = serve ] || exit 2
if curl -s -o /dev/null "http://127.0.0.1:$port/"; then echo "Open the local UI: http://127.0.0.1:$port/auth?t=stand-in"; exit 0; fi
echo "start $1" >> "$work/starts"
[ "$2" = answers ] || { sleep 600 & trap 'kill %1; exit' TERM; wait; }
python3 "$work/page.py" "$1" & trap 'kill %1; exit' TERM; wait
CLIENT
  : > "$client/coordboard"; : > "$client/cb"
  (cd "$client" && python3 -m zipfile -c "$dir/coordboard-client-$1-$rid.zip" coordboard-client coordboard cb)
  cp "$here/coordboard-cloud.sh" "$dir/"
  (cd "$dir" && sha256sum "coordboard-client-$1-$rid.zip" coordboard-cloud.sh > SHA256SUMS.txt)
  echo "$1" > "$www/latest"
}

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
        open("$work/signins", "a").write("signin\n"); self.answer(200, {"authorizeUrl": "https://board.test/connect/authorize?x=1"})
http.server.ThreadingHTTPServer.allow_reuse_address = True
http.server.ThreadingHTTPServer(("127.0.0.1", $port), H).serve_forever()
PAGE

cat > "$work/releases.py" <<RELEASES
import http.server, os
class H(http.server.SimpleHTTPRequestHandler):
    def log_message(self, *a): pass
    def latest(self):
        if self.path != "/releases/latest": return False
        self.send_response(302); self.send_header("Location", "http://127.0.0.1:$releases_port/releases/tag/v" + open("$www/latest").read().strip()); self.end_headers(); return True
    def do_HEAD(self): self.latest() or super().do_HEAD()
    def do_GET(self):
        open("$work/downloads", "a").write(self.path + "\n"); self.latest() or super().do_GET()
os.chdir("$www")
http.server.ThreadingHTTPServer(("127.0.0.1", $releases_port), H).serve_forever()
RELEASES
python3 "$work/releases.py" &
for _ in $(seq 50); do curl -s -o /dev/null "http://127.0.0.1:$releases_port/" && break; sleep 0.1; done

cloud() { # cloud <script> <arguments>: like a person's shell in the cloud session
  : > "$work/downloads"; : > "$work/starts"
  local script="$1"; shift
  env -i HOME="$home" PATH="$tools:/usr/local/bin:/usr/bin:/bin" no_proxy=127.0.0.1 COORDBOARD_CLIENT_REPO="http://127.0.0.1:$releases_port" \
    COORDBOARD_START_SECONDS=5 bash "$script" "$@" > "$work/out" 2>&1
}
fresh() {
  pkill -f keep-coordboard-client.sh || true; pkill -x coordboard-clie || true; sleep 1
  rm -rf "$home"; mkdir -p "$home/.config/coordboard"; printf '{"port": %s}' "$port" > "$home/.config/coordboard/client.json"
  echo "not enrolled" > "$work/device"; : > "$work/signins"
}
installed="$home/.local/share/coordboard-client"
kept="$home/.local/bin/coordboard-cloud.sh"
version() { "$installed/coordboard-client" --version 2>/dev/null || echo none; }
running() { pgrep -x coordboard-clie > /dev/null; }

# The server's health check must not leave the machine.
board="http://127.0.0.1:$releases_port"

# --- an empty machine
release 1.2.1 answers
fresh
expect "an empty machine: up ends well" cloud "$here/coordboard-cloud.sh" up --server "$board" --project acme
expect "the published client is installed" test "$(version)" = "1.2.1+abcdef0"
expect "and runs" running
expect "it says version, size and time" grep -qE 'Installed coordboard-client 1\.2\.1: [0-9]+ MB, checksum ok, [0-9]+ s' "$work/out"
expect "the sign-in starts" said "https://board.test/connect/authorize?x=1"
expect "board and project are saved" grep -q '"project": "ACME"' "$home/.config/coordboard/client.json"
expect "no repository, no SDK, no package system" test ! -s "$calls"
expect "only the release's files are downloaded" test "$(grep -vc -E '^/(releases/|health$)' "$work/downloads")" = 0
expect "the script is kept for later" test -x "$kept"

# --- again
echo approved > "$work/device"; : > "$work/signins"
expect "again on a signed-in machine: up ends well" cloud "$kept" up --server "$board" --project ACME
refute "nothing big is downloaded" grep -q '\.zip' "$work/downloads"
expect "the client is not restarted" test ! -s "$work/starts"
expect "no new sign-in" test ! -s "$work/signins"
refute "another project is refused" cloud "$kept" up --server "$board" --project OTHER
expect "and the first one stays" grep -q '"project": "ACME"' "$home/.config/coordboard/client.json"

# --- update
release 1.3.0 answers
expect "update ends well" cloud "$kept" update
expect "the new client is installed" test "$(version)" = "1.3.0+abcdef0"
expect "and was started" grep -qx 'start 1.3.0' "$work/starts"
expect "the one from before is gone" test ! -e "$installed.previous"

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

[ "$failed" = 0 ] && echo "all checks passed" || { echo "some checks FAILED"; exit 1; }
