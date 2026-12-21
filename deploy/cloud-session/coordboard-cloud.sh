#!/usr/bin/env bash
# coordboard-client in a Claude Code cloud session (or any Linux container without systemd): install, build, run,
# connect and keep it running. Safe to run again: every step checks what is already done.
#
#   coordboard-cloud.sh up [--server URL] [--project KEY]   install + build + start the client and its restart daemon,
#                                                            add the startup triggers; with --project, start sign-in
#   coordboard-cloud.sh signin                              print a new sign-in link (open it in your own browser)
#   coordboard-cloud.sh callback '<127.0.0.1 address>'      finish sign-in with the address your browser landed on
#   coordboard-cloud.sh link <handle> [--folder DIR | --from REPO_DIR]
#                                                            connect the board agent <handle> (Claude Code) in its folder
#   coordboard-cloud.sh status                              daemon, version, sign-in, device and push connection
#   coordboard-cloud.sh keepalive [SECONDS]                 heartbeat for the session's background task (see README)
#   coordboard-cloud.sh update                              pull, rebuild and restart the client
#   coordboard-cloud.sh stop                                stop the restart daemon and the client
#
# Nothing secret is printed except the local page link (127.0.0.1 only). The keyring password is generated once and
# kept in ~/.config/coordboard/keyring.pass (mode 600).
set -euo pipefail

CLIENT_REPO_URL="${COORDBOARD_CLIENT_REPO:-https://github.com/amro93/coordboard-client.git}"
DEFAULT_SERVER="https://api.coordboard.com"
BIN="$HOME/.local/bin"
DATA="$HOME/.local/share/coordboard"
CONF="$HOME/.config/coordboard"
PASSFILE="$CONF/keyring.pass"
JAR="$CONF/.local-page.cookies"
SCRIPT_PATH="$(readlink -f "${BASH_SOURCE[0]}")"
export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$PATH" DOTNET_ROOT="$HOME/.dotnet" DOTNET_CLI_TELEMETRY_OPTOUT=1

say() { printf '\033[1m==>\033[0m %s\n' "$*"; }
die() { printf 'error: %s\n' "$*" >&2; exit 1; }
as_root() { if [ "$(id -u)" -eq 0 ]; then "$@"; else sudo "$@"; fi; }
port() { python3 -c 'import json,sys;print(json.load(open(sys.argv[1])).get("port",7788))' "$CONF/client.json" 2>/dev/null || echo 7788; }

# The client's checkout: the one this script is in, else ~/coordboard-client (cloned on first use).
repo_dir() {
  local here; here="$(git -C "$(dirname "$SCRIPT_PATH")" rev-parse --show-toplevel 2>/dev/null || true)"
  if [ -n "$here" ] && [ -d "$here/src/Client/Coordboard.Client" ]; then echo "$here"; else echo "$HOME/coordboard-client"; fi
}

install_deps() {
  local need=()
  command -v secret-tool >/dev/null || need+=(libsecret-tools)
  command -v gnome-keyring-daemon >/dev/null || need+=(gnome-keyring)
  command -v dbus-run-session >/dev/null || need+=(dbus)
  command -v git >/dev/null || need+=(git)
  command -v curl >/dev/null || need+=(curl)
  if [ ${#need[@]} -gt 0 ]; then
    say "Installing ${need[*]}"
    as_root apt-get update -qq && as_root env DEBIAN_FRONTEND=noninteractive apt-get install -y -qq "${need[@]}" >/dev/null
  fi
  if ! dotnet --list-sdks 2>/dev/null | grep -q '^11\.'; then
    say "Installing the .NET 11 SDK in ~/.dotnet (hosts dot.net, builds.dotnet.microsoft.com)"
    curl -sSfL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 11.0 --install-dir "$HOME/.dotnet" >/dev/null
  fi
  command -v node >/dev/null && command -v npm >/dev/null || die "Node.js 22+ and npm are needed to install the Claude Code ACP adapter and build the local page (Claude Code cloud sessions have them)."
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

fetch_source() {
  local dir; dir="$(repo_dir)"
  if [ ! -d "$dir/.git" ] && [ ! -f "$dir/.git" ]; then
    say "Cloning the client into $dir"
    git clone -q "$CLIENT_REPO_URL" "$dir"
  elif [ -z "$(git -C "$dir" status --porcelain)" ] && [ "$(git -C "$dir" rev-parse --abbrev-ref HEAD)" = main ]; then
    say "Pulling the client (main)"
    git -C "$dir" pull -q --ff-only || say "Pull failed: building what is checked out."
  else
    say "Building the client as checked out in $dir (not on a clean main: not pulled)"
  fi
}

build_client() {
  local dir sha; dir="$(repo_dir)"; sha="$(git -C "$dir" rev-parse --short=7 HEAD)"
  say "Building the local page and the client ($sha)"
  (cd "$dir/clients/local" && npm ci --silent --no-audit --no-fund >/dev/null && npm run -s build >/dev/null 2>&1)
  rm -rf "$dir/artifacts"
  # Git config injected by some sandboxes breaks the build's git calls: build without it.
  env -u GIT_CONFIG_COUNT dotnet pack "$dir/src/Client/Coordboard.Client" -c Release -o "$dir/artifacts" -p:SourceRevisionId="$sha" -nologo -v q >/dev/null
  dotnet tool uninstall -g coordboard-client >/dev/null 2>&1 || true
  dotnet tool install -g coordboard-client --add-source "$dir/artifacts" >/dev/null
  say "Installed $(coordboard-client --version 2>/dev/null | head -1)"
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
  cat > "$BIN/keep-coordboard-client.sh" <<DAEMON
#!/usr/bin/env bash
# Keeps coordboard-client serve running in its own keyring session: restarts it 10 s after any exit (written by coordboard-cloud.sh).
export PATH="\$HOME/.dotnet:\$HOME/.dotnet/tools:$acp_path:\$PATH" DOTNET_ROOT="\$HOME/.dotnet" COORDBOARD_NO_BROWSER=1
[ -z "\${CLAUDE_CODE_EXECUTABLE:-}" ] && command -v claude >/dev/null && export CLAUDE_CODE_EXECUTABLE="\$(command -v claude)"
cd "\$HOME"
while true; do
  echo "\$(date -u +%FT%TZ) starting coordboard-client"
  dbus-run-session -- sh -c 'gnome-keyring-daemon --unlock --components=secrets < "$PASSFILE" >/dev/null 2>&1; exec coordboard-client serve' 2>&1 | grep -v dbus-daemon
  echo "\$(date -u +%FT%TZ) coordboard-client exited; restarting in 10 s"
  sleep 10
done
DAEMON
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

client_pid() { pgrep -x coordboard-clie | head -1; }

wait_for_client() {
  local p; p="$(port)"
  for _ in $(seq 1 60); do
    curl -s -o /dev/null "http://127.0.0.1:$p/" && return 0
    sleep 1
  done
  die "the client did not answer on 127.0.0.1:$p: see $DATA/keep-client.log"
}

# Runs a client command in the running client's D-Bus session, so it reads the same keyring.
in_client_session() {
  local pid; pid="$(client_pid)"; [ -n "$pid" ] || die "the client is not running: run '$0 up'"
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

cmd_signin() {
  [ -f "$CONF/client.json" ] && grep -q '"project": *"[^"]' "$CONF/client.json" || die "no project yet: run '$0 up --project KEY' (and --server URL for another board)"
  local_page
  local url; url="$(API_PATH=signin api -X POST | python3 -c 'import json,sys;print(json.load(sys.stdin).get("authorizeUrl",""))' 2>/dev/null || true)"
  [ -n "$url" ] || die "the client refused to start sign-in: see '$0 status'"
  cat <<MSG

Sign in from your own browser (within 10 minutes):
  $url

Your browser then lands on http://127.0.0.1:$(port)/callback?code=... and says it can't connect: that is expected.
Copy that whole address and run:  $0 callback '<the address>'
MSG
}

cmd_callback() {
  local url="${1:-}"
  case "$url" in "http://127.0.0.1:"*"/callback?"*|"http://localhost:"*"/callback?"*) ;; *) die "give the whole http://127.0.0.1:<port>/callback?code=...&state=... address";; esac
  local code; code="$(curl -s -o /dev/null -w '%{http_code}' -- "$url")"
  if [ "$code" = 302 ]; then say "Signed in: this device is enrolled. A project admin approves it under Devices (yours is approved at once if you are the admin)."
  else die "the callback returned HTTP $code (a sign-in link is good for 10 minutes and one use: run '$0 signin' for a new one)"; fi
}

cmd_link() {
  local handle="${1:-}"; shift || true
  [[ "$handle" =~ ^[a-z0-9][a-z0-9-]{0,62}$ ]] || die "usage: $0 link <handle> [--folder DIR | --from REPO_DIR]"
  local folder="" from=""
  while [ $# -gt 0 ]; do case "$1" in --folder) folder="$2"; shift 2;; --from) from="$2"; shift 2;; *) die "unknown option $1";; esac; done
  if [ -z "$folder" ]; then
    local key; key="$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1])).get("project","").lower())' "$CONF/client.json")"
    folder="$HOME/projects/${key:+$key-}$handle"
  fi
  if [ ! -d "$folder" ]; then
    if [ -n "$from" ]; then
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
  if pgrep -f keep-coordboard-client.sh >/dev/null; then say "Restart daemon: running"; else say "Restart daemon: not running ($0 up)"; fi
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

cmd_up() {
  local server="" project=""
  while [ $# -gt 0 ]; do case "$1" in --server) server="$2"; shift 2;; --project) project="$2"; shift 2;; *) die "unknown option $1";; esac; done
  install_deps
  fetch_source
  build_client
  keyring_password
  install_daemon
  install_triggers
  restart_daemon
  say "Starting the client"
  sleep 2; wait_for_client
  if [ -n "$project" ]; then
    SERVER_CHECK="${server:-$DEFAULT_SERVER}"
    curl -s -o /dev/null --max-time 10 "$SERVER_CHECK/health" || die "$SERVER_CHECK is not reachable: allow its host in the session's network settings, then run this again."
    in_client_session coordboard-client connect --server "${server:-$DEFAULT_SERVER}" --project "$project" >/dev/null
    sleep 2
    cmd_signin
  else
    say "Client running. Next: $0 up --project KEY (or $0 signin if already set), then $0 link <handle>."
  fi
}

case "${1:-}" in
  up) shift; cmd_up "$@";;
  signin) cmd_signin;;
  callback) shift; cmd_callback "$@";;
  link) shift; cmd_link "$@";;
  status) cmd_status;;
  keepalive) shift; cmd_keepalive "$@";;
  update) fetch_source; build_client; install_daemon; restart_daemon; sleep 2; wait_for_client; say "Restarted";;
  stop) pkill -f keep-coordboard-client.sh || true; restart_client; say "Stopped";;
  *) sed -n '2,20p' "$SCRIPT_PATH" | sed 's/^# \{0,1\}//'; exit 1;;
esac
