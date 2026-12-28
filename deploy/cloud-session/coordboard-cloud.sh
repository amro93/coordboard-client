#!/usr/bin/env bash
# coordboard-client in a Claude Code cloud session (or any Linux container without systemd): download the published client,
# run it, connect it and keep it running. No repository, no SDK, nothing is built here. Safe to run again.
#
#   coordboard-cloud.sh up [--server URL] [--project KEY]   install + start the client and its restart daemon,
#                                                            add the startup triggers; with --project, sign in
#   coordboard-cloud.sh signin [--wait]                     show a short code to approve on the board in any browser; the
#                                                            board then makes this computer's agent. --wait waits for it
#   coordboard-cloud.sh link <handle> [--folder DIR | --from REPO_DIR]
#                                                            connect an agent the board has already (Claude Code) in its folder
#   coordboard-cloud.sh status                              daemon, version, sign-in, device and push connection
#   coordboard-cloud.sh keepalive [SECONDS]                 heartbeat for the session's background task (see README)
#   coordboard-cloud.sh update                              take the latest published client and restart it
#   coordboard-cloud.sh stop                                stop the restart daemon and the client
#   coordboard-cloud.sh signin --browser                    sign in without a short code: a link for your own browser, then
#   coordboard-cloud.sh callback '<127.0.0.1 address>'      the address it landed on (after a lost sign-in; see README)
#
# The short code is shown on the screen and written to no file; no other secret is printed. The keyring password is generated
# once and kept in ~/.config/coordboard/keyring.pass (mode 600).
set -euo pipefail

RELEASES="${COORDBOARD_CLIENT_REPO:-https://github.com/amro93/coordboard-client}"
RELEASES="${RELEASES%.git}"
# The folder and marker of https://coordboard.com/install.sh: either one updates the other's install.
INSTALL_DIR="${COORDBOARD_INSTALL_DIR:-$HOME/.local/share/coordboard-client}"
MARKER=".coordboard-client-install"
DEFAULT_SERVER="https://api.coordboard.com"
BIN="$HOME/.local/bin"
DATA="$HOME/.local/share/coordboard"
CONF="$HOME/.config/coordboard"
PASSFILE="$CONF/keyring.pass"
JAR="$CONF/.local-page.cookies"
SCRIPT_PATH="$(readlink -f "${BASH_SOURCE[0]}")"
# How the messages name this script: the kept copy once it is there, because a new shell may not find it otherwise.
SELF="$0"; [ ! -x "$BIN/coordboard-cloud.sh" ] || SELF="$BIN/coordboard-cloud.sh"
export PATH="$INSTALL_DIR:$BIN:$PATH"

say() { printf '\033[1m==>\033[0m %s\n' "$*"; }
die() { printf 'error: %s\n' "$*" >&2; exit 1; }
as_root() { if [ "$(id -u)" -eq 0 ]; then "$@"; else sudo "$@"; fi; }
port() { python3 -c 'import json,sys;print(json.load(open(sys.argv[1])).get("port",7788))' "$CONF/client.json" 2>/dev/null || echo 7788; }

install_deps() {
  local need=()
  command -v secret-tool >/dev/null || need+=(libsecret-tools)
  command -v gnome-keyring-daemon >/dev/null || need+=(gnome-keyring)
  command -v dbus-run-session >/dev/null || need+=(dbus)
  command -v curl >/dev/null || need+=(curl)
  command -v python3 >/dev/null || need+=(python3)
  if [ ${#need[@]} -gt 0 ]; then
    say "Installing ${need[*]}"
    as_root apt-get update -qq && as_root env DEBIAN_FRONTEND=noninteractive apt-get install -y -qq "${need[@]}" >/dev/null
  fi
  command -v node >/dev/null && command -v npm >/dev/null || die "Node.js 22+ and npm are needed to install the Claude Code ACP adapter (Claude Code cloud sessions have them)."
  local node_major
  node_major="$(node -p 'process.versions.node.split(".")[0]' 2>/dev/null || echo 0)"
  if ! command -v claude-agent-acp >/dev/null && [ "${node_major:-0}" -lt 22 ]; then
    die "Node.js 22+ is needed to install the Claude Code ACP adapter (@agentclientprotocol/claude-agent-acp@0.118.1); found $(node --version 2>/dev/null || echo none)."
  fi
  if ! command -v claude-agent-acp >/dev/null; then
    say "Installing the Claude Code ACP adapter (@agentclientprotocol/claude-agent-acp@0.118.1)"
    npm install -g --silent @agentclientprotocol/claude-agent-acp@0.118.1 >/dev/null
  fi
  command -v claude >/dev/null || say "Claude Code (claude) is not on PATH: the client can't wake a Claude Code agent until it is."
}

# The version in a folder ("1.2.1" of "1.2.1+f547586"); nothing when no client starts from there.
version_in() { "$1/coordboard-client" --version 2>/dev/null | head -1 | cut -d+ -f1 || true; }

# Finds the latest release and reads its checksums into $WORK. Sets TAG and VERSION.
latest_release() {
  local url
  url="$(curl -fsSI -o /dev/null -w '%{redirect_url}' "$RELEASES/releases/latest")" || die "could not reach $RELEASES/releases/latest: allow its host in the session's network settings, then run this again. Nothing was changed."
  case "$url" in */releases/tag/v*) TAG="${url##*/}"; VERSION="${TAG#v}";; *) die "no published client found at $RELEASES/releases (got '$url'). Nothing was changed.";; esac
  WORK="$(mktemp -d)"; trap 'rm -rf "$WORK"' EXIT
  curl -fsSL -o "$WORK/SHA256SUMS.txt" "$RELEASES/releases/download/$TAG/SHA256SUMS.txt" || die "could not download the checksums of $TAG. Nothing was changed."
}

checksum_of() { awk -v f="$1" '{ n = $2; sub(/^\*/, "", n); if (n == f) { print tolower($1); exit } }' "$WORK/SHA256SUMS.txt"; }

# Downloads one file of the release into $WORK and stops unless its checksum is the published one.
fetch_checked() {
  local file="$1" wanted got; wanted="$(checksum_of "$file")"
  [[ "$wanted" =~ ^[0-9a-f]{64}$ ]] || die "release $TAG has no checksum for $file. Nothing was changed."
  curl -fsSL -o "$WORK/$file" "$RELEASES/releases/download/$TAG/$file" || die "could not download $file of $TAG. Nothing was changed."
  got="$(sha256sum "$WORK/$file" | cut -d' ' -f1)"
  [ "$got" = "$wanted" ] || die "$file is damaged or was changed on the way (checksum $got, expected $wanted): it was not used. Nothing was changed; run this again."
}

# Puts the latest published client into $INSTALL_DIR; the one from before stays in $INSTALL_DIR.previous until the new one runs.
# Sets INSTALLED=1 when it changed something.
install_client() {
  local arch rid file now started; INSTALLED=0; started="$(date +%s)"
  case "$(uname -m)" in x86_64|amd64) arch=x64;; arm64|aarch64) arch=arm64;; *) die "no published client for the CPU $(uname -m): there are builds for x64 and arm64";; esac
  rid="linux-$arch"; file="coordboard-client-$VERSION-$rid.zip"
  if [ -e "$INSTALL_DIR" ] && [ ! -f "$INSTALL_DIR/$MARKER" ] && [ ! -f "$INSTALL_DIR/coordboard-client" ] && [ -n "$(ls -A "$INSTALL_DIR" 2>/dev/null)" ]; then
    die "$INSTALL_DIR holds something else than a coordboard-client: move it, or set COORDBOARD_INSTALL_DIR to another folder"
  fi
  now="$(version_in "$INSTALL_DIR")"
  if [ "$now" = "$VERSION" ]; then say "coordboard-client $VERSION is installed already"; return; fi
  # The board may have updated this client to a build after the release: never go back behind it.
  if [ -n "$now" ] && [ "$(printf '%s\n%s\n' "$now" "$VERSION" | sort -V | tail -1)" = "$now" ]; then say "coordboard-client $now is installed; the published release is $VERSION: kept"; return; fi
  say "Downloading coordboard-client $VERSION ($rid)"
  fetch_checked "$file"
  local new="$INSTALL_DIR.new"
  rm -rf "$new"; mkdir -p "$new"
  python3 -m zipfile -e "$WORK/$file" "$new" || die "could not unpack $file (disk full?). Nothing was changed."
  chmod +x "$new/coordboard-client" "$new/coordboard" "$new/cb" 2>/dev/null || true # python's unzip drops the file modes
  if [ "$(version_in "$new")" != "$VERSION" ]; then rm -rf "$new"; die "the downloaded client $VERSION does not start on this machine. Nothing was changed."; fi
  : > "$new/$MARKER"
  if [ -n "$now" ]; then rm -rf "$INSTALL_DIR.previous"; mv "$INSTALL_DIR" "$INSTALL_DIR.previous"; else rm -rf "$INSTALL_DIR"; fi
  mv "$new" "$INSTALL_DIR"
  mkdir -p "$BIN"; ln -sfn "$INSTALL_DIR/coordboard-client" "$BIN/coordboard-client"
  INSTALLED=1
  say "Installed coordboard-client $VERSION${now:+ (before: $now)}: $(( $(stat -c %s "$WORK/$file") / 1000000 )) MB, checksum ok, $(( $(date +%s) - started )) s"
  [ ! -e "$HOME/.dotnet/tools/coordboard-client" ] || say "The client built here earlier (~/.dotnet/tools) is no longer used. To remove it: dotnet tool uninstall -g coordboard-client"
}

# This script beside the client, so that the later commands need no download: ~/.local/bin/coordboard-cloud.sh.
keep_script() {
  mkdir -p "$BIN"
  [ "$SCRIPT_PATH" = "$(readlink -f "$BIN/coordboard-cloud.sh" 2>/dev/null || true)" ] || install -m 755 "$SCRIPT_PATH" "$BIN/coordboard-cloud.sh"
  SELF="$BIN/coordboard-cloud.sh"
}

keyring_password() {
  mkdir -p "$CONF"; chmod 700 "$CONF"
  [ -s "$PASSFILE" ] && return
  if [ -n "${COORDBOARD_KEYRING_PASSWORD:-}" ]; then
    printf '%s' "$COORDBOARD_KEYRING_PASSWORD" > "$PASSFILE"
  elif ls "$HOME/.local/share/keyrings/"*.keyring >/dev/null 2>&1; then
    die "A keyring already exists in ~/.local/share/keyrings: run again with COORDBOARD_KEYRING_PASSWORD set to its password (or remove it to start over)."
  else
    head -c 24 /dev/urandom | base64 | tr -d '/+=\n' > "$PASSFILE"
  fi
  chmod 600 "$PASSFILE"
}

install_daemon() {
  mkdir -p "$BIN" "$DATA"
  local acp_path; acp_path="$(dirname "$(command -v claude-agent-acp 2>/dev/null || command -v node)")"
  local keep; keep="$(mktemp)"
  cat > "$keep" <<DAEMON
#!/usr/bin/env bash
# Keeps coordboard-client serve running in its own keyring session: restarts it 10 s after any exit (written by coordboard-cloud.sh).
export PATH="$INSTALL_DIR:\$HOME/.local/bin:$acp_path:\$PATH" COORDBOARD_NO_BROWSER=1
# A .NET SDK of this machine's own stays there for the agents; the client doesn't need it.
[ -d "\$HOME/.dotnet" ] && export PATH="\$PATH:\$HOME/.dotnet:\$HOME/.dotnet/tools" DOTNET_ROOT="\$HOME/.dotnet"
[ -z "\${CLAUDE_CODE_EXECUTABLE:-}" ] && command -v claude >/dev/null && export CLAUDE_CODE_EXECUTABLE="\$(command -v claude)"
cd "\$HOME"
while true; do
  echo "\$(date -u +%FT%TZ) starting coordboard-client"
  dbus-run-session -- sh -c 'gnome-keyring-daemon --unlock --components=secrets < "$PASSFILE" >/dev/null 2>&1; exec coordboard-client serve' 2>&1 | grep -v dbus-daemon
  echo "\$(date -u +%FT%TZ) coordboard-client exited; restarting in 10 s"
  sleep 10
done
DAEMON
  DAEMON_CHANGED=0
  if ! cmp -s "$keep" "$BIN/keep-coordboard-client.sh"; then DAEMON_CHANGED=1; cat "$keep" > "$BIN/keep-coordboard-client.sh.new"; mv "$BIN/keep-coordboard-client.sh.new" "$BIN/keep-coordboard-client.sh"; fi
  rm -f "$keep"
  cat > "$BIN/start-coordboard-client-daemon.sh" <<'START'
#!/usr/bin/env bash
# Starts the coordboard-client restart daemon unless it already runs. Safe to call any number of times.
pgrep -f keep-coordboard-client.sh >/dev/null && exit 0
mkdir -p "$HOME/.local/share/coordboard"
setsid nohup "$HOME/.local/bin/keep-coordboard-client.sh" >> "$HOME/.local/share/coordboard/keep-client.log" 2>&1 < /dev/null &
exit 0
START
  chmod +x "$BIN/keep-coordboard-client.sh" "$BIN/start-coordboard-client-daemon.sh"
}

install_triggers() {
  local line="[ -x \"\$HOME/.local/bin/start-coordboard-client-daemon.sh\" ] && \"\$HOME/.local/bin/start-coordboard-client-daemon.sh\" >/dev/null 2>&1 # keep coordboard-client running"
  for rc in "$HOME/.bashrc" "$HOME/.profile"; do
    touch "$rc"
    # At the top: .bashrc returns early for non-interactive shells.
    grep -q 'start-coordboard-client-daemon.sh' "$rc" || { printf '%s\n' "$line" | cat - "$rc" > "$rc.tmp" && mv "$rc.tmp" "$rc"; }
  done
  # Claude Code's SessionStart hook: starts the daemon whenever this session (and its container) starts.
  mkdir -p "$HOME/.claude"
  python3 - "$HOME/.claude/settings.json" "$BIN/start-coordboard-client-daemon.sh" <<'PY'
import json, os, sys
path, cmd = sys.argv[1], sys.argv[2]
s = json.load(open(path)) if os.path.exists(path) and os.path.getsize(path) else {}
starts = s.setdefault("hooks", {}).setdefault("SessionStart", [])
if not any(h.get("command") == cmd for e in starts for h in e.get("hooks", [])):
    starts.append({"hooks": [{"type": "command", "command": cmd}]})
    json.dump(s, open(path, "w"), indent=2)
PY
}

# The client that serves, not a connect, wait or mcp beside it. Empty when none runs (pgrep then fails, which must not end
# the script).
client_pid() {
  local pid
  for pid in $(pgrep -x coordboard-clie || true); do
    if { tr '\0' '\n' < "/proc/$pid/cmdline"; } 2>/dev/null | grep -qx serve; then echo "$pid"; return; fi
  done
}

# The client runs and its local page answers.
client_answers() {
  local p tries="${1:-60}"; p="$(port)"
  for _ in $(seq 1 "$tries"); do
    [ -n "$(client_pid)" ] && curl -s -o /dev/null --noproxy '*' "http://127.0.0.1:$p/" && return 0
    sleep 1
  done
  return 1
}

# Starts what was installed. A new client that does not answer is taken out again and the one from before runs on.
start_client() {
  if [ "$INSTALLED" = 0 ] && [ "$DAEMON_CHANGED" = 0 ] && pgrep -f keep-coordboard-client.sh >/dev/null && client_answers 3; then
    say "The client runs already: it was not restarted"; return
  fi
  say "Starting the client"
  restart_daemon
  if client_answers "${COORDBOARD_START_SECONDS:-60}"; then rm -rf "$INSTALL_DIR.previous"; return; fi
  if [ "$INSTALLED" = 1 ] && [ -d "$INSTALL_DIR.previous" ]; then
    rm -rf "$INSTALL_DIR"; mv "$INSTALL_DIR.previous" "$INSTALL_DIR"
    restart_daemon
    if client_answers "${COORDBOARD_START_SECONDS:-60}"; then die "coordboard-client $VERSION did not answer after its start, so $(version_in "$INSTALL_DIR") was put back and runs: see $DATA/keep-client.log"; fi
  fi
  die "the client did not answer on 127.0.0.1:$(port): see $DATA/keep-client.log"
}

# Runs a client command in the running client's D-Bus session, so it reads the same keyring.
in_client_session() {
  local pid; pid="$(client_pid)"; [ -n "$pid" ] || die "the client is not running: run '$SELF up'"
  export "$(tr '\0' '\n' < "/proc/$pid/environ" | grep '^DBUS_SESSION_BUS_ADDRESS=')"
  "$@"
}

# Signs this shell in to the local page (the page link's secret goes to a cookie file, never to the output).
local_page() {
  local link; link="$(in_client_session coordboard-client serve 2>/dev/null | grep -o 'http://127.0.0.1:[0-9]*/auth?t=[^ ]*' | head -1)"
  [ -n "$link" ] || die "could not get the local page link from the running client"
  curl -s -c "$JAR" -o /dev/null "$link"; chmod 600 "$JAR"
}

api() { local p; p="$(port)"; curl -s -b "$JAR" "$@" -- "http://127.0.0.1:$p/api/local/${API_PATH}"; }

conf_value() { python3 -c 'import json,sys;print(json.load(open(sys.argv[1])).get(sys.argv[2]) or "")' "$CONF/client.json" "$1" 2>/dev/null || true; }

# The short code (RFC 8628). The running client makes it and waits for the approval by itself, also after this command has
# ended; "connect" shows it, and asked again it shows the same code while that is valid. At a terminal this waits to the end.
# Without one the output is often read only when the command has ended (an agent's shell), so it ends once the code is
# there, and "signin --wait" waits, a piece at a time.
cmd_signin() {
  local mode=show seconds=30
  [ ! -t 1 ] || { mode=wait; seconds=660; }
  while [ $# -gt 0 ]; do
    case "$1" in
      --wait) mode=wait; [ -t 1 ] || seconds="${COORDBOARD_WAIT_SECONDS:-100}";;
      --browser) mode=browser;;
      *) die "unknown option $1";;
    esac
    shift
  done
  local project server; project="$(conf_value project)"; server="$(conf_value server)"
  [ -n "$project" ] && [ -n "$server" ] || die "no project yet: run '$SELF up --project KEY' (and --server URL for another board)"
  [ -n "$(client_pid)" ] || die "the client is not running: run '$SELF up'"
  if [ "$mode" = browser ]; then browser_signin; return; fi

  local lines pid line rc=0 end asked="" agent="" again="" old="" same=""
  end=$(( $(date +%s) + seconds ))
  exec {lines}< <(in_client_session exec timeout -k 5 "$((seconds + 10))" coordboard-client connect --server "$server" --project "$project" --app claude 2>&1 < /dev/null)
  pid=$!
  # Whatever ends this command, no connect stays behind.
  trap 'kill "${CONNECT_PID:-}" 2>/dev/null || true; rm -rf "${WORK:-}"' EXIT; CONNECT_PID="$pid"
  while [ "$(date +%s)" -lt "$end" ]; do
    rc=0; IFS= read -r -t 1 -u "$lines" line || rc=$?
    if [ "$rc" -gt 128 ]; then continue; elif [ "$rc" != 0 ]; then break; fi
    case "$line" in
      "coordboard-client is already running"*|"Open the local UI:"*) continue;; # the page link holds a secret
      *"Sign in for it on the local page."*|*"is an older build and can't make a new code"*) old=1; continue;;
    esac
    [[ "$line" =~ agents?\ ([a-z0-9][a-z0-9,\ -]*[a-z0-9])(\ created\ by|\.\ Nothing\ to\ do|\.\ No\ new|\ \(this) ]] && agent="${BASH_REMATCH[1]}"
    [[ "$line" != "Signed in again to project "* ]] || again=1
    printf '%s\n' "${line/For a new code, open a new terminal window and run the same connect command there; the client keeps running./For a new code, run: $SELF signin}"
    [ "$line" != "The code from before is still valid:" ] || same=1
    # A code nobody was shown yet is never waited on without a terminal: the person has to get it first.
    if [ "$line" = "Waiting for the board approval..." ]; then asked=1; [ "$mode" = wait ] && { [ -n "$same" ] || [ -t 1 ]; } || break; fi
  done
  if [ "$rc" = 0 ] || [ "$rc" -gt 128 ]; then # the code is there and nobody has approved it so far
    kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; CONNECT_PID=""; exec {lines}<&-
    [ -n "$asked" ] || die "the client gave no code within $seconds seconds: see '$SELF status', then run '$SELF signin' again"
    if [ "$mode" = wait ] && [ -z "$same" ] && [ ! -t 1 ]; then
      say "This is a new code. One that was shown before is no longer good: it ran out or was refused. Give the person this one, then run: $SELF signin --wait"
      exit 3
    elif [ "$mode" = wait ]; then
      say "Not approved yet. The code above stays valid for 10 minutes from when it was made. Run again to go on waiting: $SELF signin --wait"
      exit 3
    fi
    cat <<MSG

Give the person who owns this computer's agent the link and the code. They open the link in any browser, on any device,
compare the code and approve it within 10 minutes. Only approve a code you asked for yourself.
The client goes on by itself after the approval. Then run:  $SELF signin --wait
It waits for the approval and names the agent, or shows a new code when this one ran out or was refused.
MSG
    return
  fi
  rc=0; wait "$pid" || rc=$?; CONNECT_PID=""; exec {lines}<&-
  if [ -n "$old" ]; then
    say "This client ($(version_in "$INSTALL_DIR")) can't make a short code yet; the next release can ($SELF update). Until then, sign in with your browser:"
    browser_signin; return
  fi
  [ "$rc" = 0 ] || exit 1
  if [ -n "$agent" ]; then say "Ready: $agent. The client makes its work folder in ~/projects and starts it when the board has work for it. See '$SELF status'."
  elif [ -n "$again" ]; then say "Ready: signed in again, with the agents this computer had. See '$SELF status'."
  else say "Signed in, but this computer has no agent yet: add one on the board's Team page, then run '$SELF link <handle>'."; fi
}

# The browser way: only for "signin --browser" and a client that can't make a code. A computer that has its agents keeps them;
# for one without, the board makes an agent (a client up to 1.3.0 only signs it in). Signed in already: the client gives no link.
browser_signin() {
  local_page
  local url; url="$(API_PATH=signin api -X POST | python3 -c '
import json,sys
d=json.load(sys.stdin)
print(d.get("authorizeUrl") or ("connected "+" ".join(l["text"] for l in d.get("lines") or []) if d.get("state")=="connected" else ""))' 2>/dev/null || true)"
  if [[ "$url" == "connected "* ]]; then say "Signed in already. ${url#connected }"; return; fi
  [ -n "$url" ] || die "the client refused to start sign-in: see '$SELF status'"
  cat <<MSG

Sign in from your own browser (within 10 minutes):
  $url

Your browser then lands on http://127.0.0.1:$(port)/callback?code=... and says it can't connect: that is expected.
Copy that whole address and run:  $SELF callback '<the address>'
MSG
}

cmd_callback() {
  local url="${1:-}"
  case "$url" in "http://127.0.0.1:"*"/callback?"*|"http://localhost:"*"/callback?"*) ;; *) die "give the whole http://127.0.0.1:<port>/callback?code=...&state=... address";; esac
  local code; code="$(curl -s -o /dev/null -w '%{http_code}' -- "$url")"
  if [ "$code" = 302 ]; then say "Signed in: this device is enrolled. A project admin approves it under Devices (yours is approved at once if you are the admin)."
  else die "the callback returned HTTP $code (a sign-in link is good for 10 minutes and one use: run '$SELF signin --browser' for a new one)"; fi
}

cmd_link() {
  local handle="${1:-}"; shift || true
  [[ "$handle" =~ ^[a-z0-9][a-z0-9-]{0,62}$ ]] || die "usage: $SELF link <handle> [--folder DIR | --from REPO_DIR]"
  local folder="" from=""
  while [ $# -gt 0 ]; do case "$1" in --folder) folder="$2"; shift 2;; --from) from="$2"; shift 2;; *) die "unknown option $1";; esac; done
  if [ -z "$folder" ]; then
    local key; key="$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1])).get("project","").lower())' "$CONF/client.json")"
    folder="$HOME/projects/${key:+$key-}$handle"
  fi
  if [ ! -d "$folder" ]; then
    if [ -n "$from" ]; then
      command -v git >/dev/null || die "--from needs git"
      say "Adding a worktree of $from for $handle in $folder (branch agent/$handle)"
      git -C "$from" worktree add -q -B "agent/$handle" "$folder"
    else
      mkdir -p "$folder"
    fi
  fi
  say "Linking $handle (Claude Code) in $folder"
  (cd "$folder" && in_client_session coordboard-client link "$handle" --app claude)
}

cmd_status() {
  local p; p="$(port)"
  if pgrep -f keep-coordboard-client.sh >/dev/null; then say "Restart daemon: running"; else say "Restart daemon: not running ($SELF up)"; fi
  [ -n "$(client_pid)" ] || { say "Client: not running"; return 0; }
  local_page
  API_PATH=state api | python3 -c 'import json,sys;d=json.load(sys.stdin);print("Client:", d.get("version"), "on port", d.get("port"));[print("  agent", a.get("handle"), "-", a.get("status","")) for a in d.get("agents",[])]' 2>/dev/null || true
  API_PATH=setup api | python3 -c 'import json,sys;d=json.load(sys.stdin);print("Board:", d.get("server") or "-", "| project:", d.get("project") or "-", "| device:", d.get("deviceStatus") or "not enrolled")' 2>/dev/null || true
  API_PATH=logs api | python3 -c '
import json,sys
d=json.load(sys.stdin); items=d if isinstance(d,list) else d.get("items",[])
push=[e for e in items if e.get("kind")=="push" and ("connected" in e.get("message","") or "disconnect" in e.get("message","") or "reconnect" in e.get("message",""))]
print("Push:", (push[-1]["at"][:19]+" "+push[-1]["message"]) if push else "no connection event yet")' 2>/dev/null || true
  curl -s -o /dev/null --max-time 10 "${SERVER_CHECK:-$DEFAULT_SERVER}/health" || say "Note: ${SERVER_CHECK:-$DEFAULT_SERVER} is not reachable: allow its host in the session's network settings."
}

cmd_keepalive() {
  local end=$(( $(date +%s) + ${1:-7080} ))
  while [ "$(date +%s)" -lt "$end" ]; do
    "$BIN/start-coordboard-client-daemon.sh" >/dev/null 2>&1 || true
    echo "$(date -u +%FT%TZ) up=$(cut -d' ' -f1 /proc/uptime)s client=$([ -n "$(client_pid)" ] && echo up || echo down)" >> "$DATA/heartbeat.log"
    sleep 60
  done
}

restart_client() { local pid; pid="$(client_pid)"; [ -n "$pid" ] && kill "$pid" 2>/dev/null || true; }

# A daemon started from an older script keeps its old settings: replace it (the client restarts with the new one).
restart_daemon() {
  pkill -f keep-coordboard-client.sh 2>/dev/null || true
  restart_client
  for _ in $(seq 1 20); do [ -z "$(client_pid)" ] && break; sleep 0.5; done
  "$BIN/start-coordboard-client-daemon.sh"
}

# Saves the board and the project in the running client; refuses another project than the one it has.
set_project() {
  local before after
  before="$(API_PATH=settings api)"
  after="$(printf '%s' "$before" | python3 -c '
import json,sys
d=json.load(sys.stdin); server,project=sys.argv[1].rstrip("/"),sys.argv[2].strip().upper()
if d.get("project") and (d["project"],(d.get("server") or "").rstrip("/").lower())!=(project,server.lower()):
    sys.exit("error: this client already serves project %s on %s. To add another one, use its local page." % (d["project"],d.get("server")))
d.update(server=server,project=project); print(json.dumps(d))' "$1" "$2")" || exit 1
  local code; code="$(API_PATH=settings api -X PUT -H 'Content-Type: application/json' -o "$WORK/settings.out" -w '%{http_code}' -d "$after")"
  [ "$code" = 204 ] || die "the client refused project $2 on $1 (HTTP $code): $(head -c 400 "$WORK/settings.out")"
}

cmd_up() {
  local server="" project=""
  while [ $# -gt 0 ]; do case "$1" in --server) server="$2"; shift 2;; --project) project="$2"; shift 2;; *) die "unknown option $1";; esac; done
  install_deps
  keyring_password
  latest_release
  install_client
  keep_script
  install_daemon
  install_triggers
  start_client
  if [ -n "$project" ]; then
    SERVER_CHECK="${server:-$DEFAULT_SERVER}"
    curl -s -o /dev/null --max-time 10 "$SERVER_CHECK/health" || die "$SERVER_CHECK is not reachable: allow its host in the session's network settings, then run this again."
    local_page
    set_project "${server:-$DEFAULT_SERVER}" "$project"
    cmd_signin # a computer that has its agent already gets no code: the client says so
  else
    say "Client running. Next: $SELF up --project KEY (or $SELF signin if already set)."
  fi
}

# Takes the release's own copy of this script first, when it has one, and goes on with that.
cmd_update() {
  latest_release
  if [ -n "$(checksum_of coordboard-cloud.sh)" ]; then
    fetch_checked coordboard-cloud.sh
    mkdir -p "$BIN"
    install -m 755 "$WORK/coordboard-cloud.sh" "$BIN/coordboard-cloud.sh.new"
    mv "$BIN/coordboard-cloud.sh.new" "$BIN/coordboard-cloud.sh"
    rm -rf "$WORK"
    exec "$BIN/coordboard-cloud.sh" up
  fi
  rm -rf "$WORK"
  cmd_up
}

case "${1:-}" in
  up) shift; cmd_up "$@";;
  signin) shift; cmd_signin "$@";;
  callback) shift; cmd_callback "$@";;
  link) shift; cmd_link "$@";;
  status) cmd_status;;
  keepalive) shift; cmd_keepalive "$@";;
  update) cmd_update;;
  stop) pkill -f keep-coordboard-client.sh || true; restart_client; say "Stopped";;
  *) sed -n '2,19p' "$SCRIPT_PATH" | sed 's/^# \{0,1\}//'; exit 1;;
esac
