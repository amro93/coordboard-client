#!/usr/bin/env bash
# coordboard-client in a Claude Code cloud session (or any Linux container without systemd): download the published client,
# run it, connect it and keep it running. No repository, no SDK, nothing is built here, unless the published client can't be
# downloaded and you ask for --from-source. Safe to run again.
#
#   coordboard-cloud.sh up [--server URL] [--project KEY]   install + start the client and its restart daemon,
#                                                            add the startup triggers; with --project, sign in
#   coordboard-cloud.sh up --from-source [...]              only when "up" says that the published client can't be
#                                                            downloaded: build the newest release here instead
#   coordboard-cloud.sh signin [--wait]                     show a short code to approve on the board in any browser; the
#                                                            board then makes this computer's agent. --wait waits for it
#   coordboard-cloud.sh link <handle> [--folder DIR | --from REPO_DIR]
#                                                            connect an agent the board has already (Claude Code) in its folder;
#                                                            --from only for the project's own repository, when the person names it
#   coordboard-cloud.sh status                              daemon, version, sign-in, device and push connection
#   coordboard-cloud.sh keepalive [SECONDS]                 heartbeat for the session's background task (see README)
#   coordboard-cloud.sh update                              take the latest published client and restart it
#   coordboard-cloud.sh stop                                stop the restart daemon and the client
#   coordboard-cloud.sh remove [--yes]                      take coordboard off this computer again: lists what goes and asks
#                                                            once (--yes: doesn't ask); the agents' work folders stay
#   coordboard-cloud.sh signin --browser                   sign in without a short code: a link for your own browser, then
#   coordboard-cloud.sh callback '<127.0.0.1 address>'      the address it landed on (after a lost sign-in; see README)
#
# The short code is shown on the screen and written to no file; no other secret is printed. The keyring password is generated
# once and kept in ~/.config/coordboard/keyring.pass (mode 600).
set -euo pipefail

# CB-4329: on a person's own computer this would put a second client beside the installed one, or replace its sign-in.
not_here() {
  echo "error: coordboard-cloud.sh is only for a Claude Code cloud session (claude.ai/code) or a Linux container, and this is $1: nothing was downloaded or changed; to connect this computer, follow https://coordboard.com/setup-guide" >&2
  exit 1
}
case "$(uname -s)" in
  MINGW*|MSYS*|CYGWIN*) not_here "Windows";;
  Darwin) not_here "a Mac";;
esac

RELEASES="${COORDBOARD_CLIENT_REPO:-https://github.com/amro93/coordboard-client}"
RELEASES="${RELEASES%.git}"
# The folder and marker of https://coordboard.com/install.sh: either one updates the other's install.
INSTALL_DIR="${COORDBOARD_INSTALL_DIR:-$HOME/.local/share/coordboard-client}"
MARKER=".coordboard-client-install"
FROM_SOURCE=0
DEFAULT_SERVER="https://api.coordboard.com"
BIN="$HOME/.local/bin"
DATA="$HOME/.local/share/coordboard"
CONF="$HOME/.config/coordboard"
PASSFILE="$CONF/keyring.pass"
JAR="$CONF/.local-page.cookies"
CLAUDE_BEFORE="$CONF/claude-settings.before"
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
  { command -v dbus-run-session && command -v dbus-send; } >/dev/null || need+=(dbus)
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
version_in() { full_version_in "$1" | cut -d+ -f1; }
# With what comes after the "+": "source" for a client that was built here (CB-3844).
full_version_in() { "$1/coordboard-client" --version 2>/dev/null | head -1 || true; }
built_here() { [[ "$(full_version_in "$1")" == *+source ]]; }

work_folder() { [ -n "${WORK:-}" ] || { WORK="$(mktemp -d)"; trap 'rm -rf "$WORK"' EXIT; }; }

# ask URL FILE [curl options]: downloads, a second time after a moment when it did not work. ANSWER then says why not, and
# HTTP is the server's status (000 without one).
ask() {
  local url="$1" file="$2" try rc; shift 2
  for try in 1 2; do
    [ "$try" = 1 ] || sleep "${COORDBOARD_RETRY_SECONDS:-3}"
    rc=0; HTTP="$(curl -sS -o "$file" -w '%{http_code}' "$@" "$url" 2> "$WORK/curl")" || rc=$?
    if [ "$rc" = 0 ] && [[ "$HTTP" =~ ^[23] ]]; then return 0; fi
    [ "$rc" != 23 ] || die "could not save $url: is the disk full? Nothing was changed."
  done
  if [ "$rc" != 0 ]; then ANSWER="$(tail -1 "$WORK/curl")"
  else ANSWER="HTTP $HTTP $(head -c 400 "$file" 2>/dev/null | tr -cd '[:print:]' || true)"; fi
  return 1
}

# The published files can't be had: with --from-source the caller goes on and builds, otherwise this is the end. A file that is
# not there (404) and a wrong checksum are something else: they never lead to a build.
refused() {
  if [ "$FROM_SOURCE" = 1 ]; then say "The published client can't be downloaded: $ANSWER"; REFUSED=1; return; fi
  cat >&2 <<MSG
error: the published client can't be downloaded. Nothing was changed.
  Asked twice: $1
  Answer: $ANSWER
To repair it, do one of these and run the same command again:
  - HTTP 403 from GitHub in a cloud session: add the repository ${RELEASES#https://github.com/} to the session's repositories.
  - Not reachable: allow github.com and *.githubusercontent.com in the session's network settings.
If neither is possible, build the newest release here instead (some minutes, and it needs more hosts: see the README):
  bash $SELF up --from-source${UP_OPTIONS:-}
MSG
  exit 1
}

# Finds the latest release and reads its checksums into $WORK. Sets TAG and VERSION, or REFUSED=1.
latest_release() {
  local url="$RELEASES/releases/latest/download/SHA256SUMS.txt" to; REFUSED=0
  work_folder
  # Where the newest release's file is says which release that is. Not from /releases/latest: a cloud session whose
  # repositories don't include the client's gets 403 there, and only there (CB-3844).
  if ! ask "$url" "$WORK/latest" -D "$WORK/headers"; then
    [ "$HTTP" != 404 ] || die "no published client found at $RELEASES/releases. Nothing was changed."
    refused "$url"; return
  fi
  to="$(tr -d '\r' < "$WORK/headers" | sed -n 's/^[Ll]ocation: *//p' | tail -1)"
  [[ "$to" =~ /releases/download/(v[0-9][^/]*)/ ]] || die "no published client found at $RELEASES/releases (got '$to'). Nothing was changed."
  TAG="${BASH_REMATCH[1]}"; VERSION="${TAG#v}"
  release_file SHA256SUMS.txt
}

# Downloads one file of the release into $WORK, or sets REFUSED=1.
release_file() {
  local url="$RELEASES/releases/download/$TAG/$1"
  ask "$url" "$WORK/$1" -L && return
  [ "$HTTP" != 404 ] || die "release $TAG has no file $1: if it is only minutes old, wait a moment and run this again. Nothing was changed."
  refused "$url"
}

checksum_of() { awk -v f="$1" '{ n = $2; sub(/^\*/, "", n); if (n == f) { print tolower($1); exit } }' "$WORK/SHA256SUMS.txt"; }

# Downloads one file of the release into $WORK and stops unless its checksum is the published one. REFUSED=1: not downloaded.
fetch_checked() {
  local file="$1" wanted got; wanted="$(checksum_of "$file")"
  [[ "$wanted" =~ ^[0-9a-f]{64}$ ]] || die "release $TAG has no checksum for $file. Nothing was changed."
  release_file "$file"
  [ "$REFUSED" = 0 ] || return 0
  got="$(sha256sum "$WORK/$file" | cut -d' ' -f1)"
  [ "$got" = "$wanted" ] || die "$file is damaged or was changed on the way (checksum $got, expected $wanted): it was not used. Nothing was changed; run this again."
}

# The newest release's tag, asked of git: the source is there also where the release's files are refused.
newest_tag() {
  command -v git >/dev/null || die "building from source needs git. Nothing was changed."
  TAG="$(GIT_TERMINAL_PROMPT=0 git ls-remote --tags --refs "$RELEASES.git" 'v*' 2> "$WORK/git" | sed -n 's|.*refs/tags/\(v[0-9]*\.[0-9]*\.[0-9]*\)$|\1|p' | sort -V | tail -1)" || true
  [ -n "$TAG" ] || die "could not read the release tags of $RELEASES.git: $(tail -1 "$WORK/git"). Nothing was changed."
  VERSION="${TAG#v}"
}

# Builds the release $TAG into the folder $1, as the release's own workflow does (.github/workflows/build.yml).
build_from_source() {
  local new="$1" src="$WORK/source" sdk dotnet=dotnet log="$DATA/build-from-source.log"
  mkdir -p "$DATA"
  say "Building coordboard-client $VERSION from source ($TAG, $rid): some minutes"
  GIT_TERMINAL_PROMPT=0 git -c advice.detachedHead=false clone -q --depth 1 --branch "$TAG" "$RELEASES.git" "$src" > "$log" 2>&1 || die "could not clone $TAG: $(tail -1 "$log"). Nothing was changed."
  sdk="$(sed -n 's/.*"version": *"\([0-9]*\.[0-9]*\).*/\1/p' "$src/global.json" | head -1)"
  [ -n "$sdk" ] || die "$TAG doesn't say which .NET SDK it needs (global.json). Nothing was changed."
  if ! dotnet --list-sdks 2>/dev/null | grep -q "^$sdk\."; then
    dotnet="$HOME/.dotnet/dotnet"
    if ! "$dotnet" --list-sdks 2>/dev/null | grep -q "^$sdk\."; then
      say "Installing the .NET $sdk SDK in ~/.dotnet"
      ask https://dot.net/v1/dotnet-install.sh "$WORK/dotnet-install.sh" -L || die "could not download the .NET SDK's installer ($ANSWER): allow dot.net and builds.dotnet.microsoft.com in the session's network settings. The client was not changed."
      bash "$WORK/dotnet-install.sh" --channel "$sdk" --install-dir "$HOME/.dotnet" >> "$log" 2>&1 || die "could not install the .NET $sdk SDK: allow builds.dotnet.microsoft.com in the session's network settings; see $log. The client was not changed."
    fi
  fi
  (cd "$src/clients/local" && npm ci --no-audit --no-fund && npm run build) >> "$log" 2>&1 || die "could not build the local page (it needs registry.npmjs.org): see $log. The client was not changed."
  # Git settings that some sandboxes put in the environment break the build's own git calls.
  (cd "$src" && env -u GIT_CONFIG_COUNT DOTNET_CLI_TELEMETRY_OPTOUT=1 "$dotnet" publish src/Client/Coordboard.Client/Coordboard.Client.csproj -c Release -r "$rid" \
    --self-contained true -p:Version="$VERSION" -p:SourceRevisionId=source -o "$new" --nologo --disable-build-servers) >> "$log" 2>&1 || die "could not build the client (it needs api.nuget.org): see $log. The client was not changed."
}

# A Linux computer with a client of its own, running or as a systemd service, is not for this script either. One that this
# script set up is: its restart daemon says so. (The client guide has a daemon of the same name to write by hand.)
no_client_of_its_own() {
  ! grep -qsF 'written by coordboard-cloud.sh' "$BIN/keep-coordboard-client.sh" || return 0
  ! grep -qsF coordboard-client "${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"/*.service /etc/systemd/user/*.service /etc/systemd/system/*.service \
    || not_here "a computer whose coordboard-client is a systemd service"
  ! pgrep -x coordboard-clie >/dev/null || not_here "a computer where another coordboard-client runs"
}

# Puts the latest published client into $INSTALL_DIR, or with --from-source, when that can't be downloaded, the same release
# built here; the one from before stays in $INSTALL_DIR.previous until the new one runs. Sets INSTALLED=1 when it changed something.
install_client() {
  local arch rid file now what started; INSTALLED=0; started="$(date +%s)"
  case "$(uname -m)" in x86_64|amd64) arch=x64;; arm64|aarch64) arch=arm64;; *) die "no published client for the CPU $(uname -m): there are builds for x64 and arm64";; esac
  rid="linux-$arch"
  if [ -e "$INSTALL_DIR" ] && [ ! -f "$INSTALL_DIR/$MARKER" ] && [ ! -f "$INSTALL_DIR/coordboard-client" ] && [ -n "$(ls -A "$INSTALL_DIR" 2>/dev/null)" ]; then
    die "$INSTALL_DIR holds something else than a coordboard-client: move it, or set COORDBOARD_INSTALL_DIR to another folder"
  fi
  [ "$REFUSED" = 0 ] || newest_tag
  ! up_to_date || return 0
  local new="$INSTALL_DIR.new"
  if [ "$REFUSED" = 0 ]; then
    file="coordboard-client-$VERSION-$rid.zip"
    say "Downloading coordboard-client $VERSION ($rid)"
    fetch_checked "$file"
    if [ "$REFUSED" = 1 ]; then newest_tag; ! up_to_date || return 0; fi
  fi
  if [ "$REFUSED" = 0 ]; then
    rm -rf "$new"; mkdir -p "$new"
    python3 -m zipfile -e "$WORK/$file" "$new" || die "could not unpack $file (disk full?). Nothing was changed."
    chmod +x "$new/coordboard-client" "$new/coordboard" "$new/cb" 2>/dev/null || true # python's unzip drops the file modes
    what="$(( $(stat -c %s "$WORK/$file") / 1000000 )) MB, checksum ok"
  else
    build_from_source "$WORK/client"
    rm -rf "$new"; mkdir -p "$(dirname "$new")"; mv "$WORK/client" "$new"
    what="built from source ($TAG), not the published client"
  fi
  if [ "$(version_in "$new")" != "$VERSION" ]; then rm -rf "$new"; die "the new client $VERSION does not start on this machine. Nothing was changed."; fi
  : > "$new/$MARKER"
  if [ -n "$now" ]; then rm -rf "$INSTALL_DIR.previous"; mv "$INSTALL_DIR" "$INSTALL_DIR.previous"; else rm -rf "$INSTALL_DIR"; fi
  mv "$new" "$INSTALL_DIR"
  mkdir -p "$BIN"; ln -sfn "$INSTALL_DIR/coordboard-client" "$BIN/coordboard-client"
  INSTALLED=1
  say "Installed coordboard-client $VERSION${now:+ (before: $now)}: $what, $(( $(date +%s) - started )) s"
  [ "$REFUSED" = 0 ] || say "The next '$SELF update' takes the published client as soon as it can be downloaded."
  [ ! -e "$HOME/.dotnet/tools/coordboard-client" ] || say "The client built here earlier (~/.dotnet/tools) is no longer used. To remove it: dotnet tool uninstall -g coordboard-client"
}

# Nothing to install: this version is here, or a newer one. A client built here gives way to the published one of its version.
up_to_date() {
  now="$(version_in "$INSTALL_DIR")"
  [ -n "$now" ] || return 1
  if [ "$now" = "$VERSION" ]; then
    if [ "$REFUSED" = 0 ] && built_here "$INSTALL_DIR"; then return 1; fi
    say "coordboard-client $(full_version_in "$INSTALL_DIR") is installed already"; return 0
  fi
  # The board may have updated this client to a build after the release: never go back behind it.
  [ "$(printf '%s\n%s\n' "$now" "$VERSION" | sort -V | tail -1)" = "$now" ] || return 1
  say "coordboard-client $now is installed; the newest release is $VERSION: kept"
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

# The client.json that a process of the client uses, found as the client finds it. It is what tells two clients of one computer
# apart: a client holds a lock beside its file, its builds have several folders, and its helpers hand on the arguments and the
# environment. Fails for a process of someone else.
config_of() {
  local pid="$1" item home="" xdg="" file="" next=""
  [ -r "/proc/$pid/environ" ] || return 1
  while IFS= read -r -d '' item; do
    case "$item" in HOME=*) home="${item#*=}";; XDG_CONFIG_HOME=*) xdg="${item#*=}";; COORDBOARD_CLIENT_CONFIG=*) file="${item#*=}";; esac
  done 2>/dev/null < "/proc/$pid/environ"
  while IFS= read -r -d '' item; do
    if [ -n "$next" ]; then file="$item"; break; fi
    [ "$item" != --config ] || next=1
  done 2>/dev/null < "/proc/$pid/cmdline"
  [ -n "$file" ] || file="${xdg:-$home/.config}/coordboard/client.json"
  case "$file" in /*) ;; *) file="$(readlink "/proc/$pid/cwd")/$file";; esac
  readlink -m "$file"
}

# This user's processes of the client with one of these commands (serve|...) and the client.json of this script. Another client
# on the computer, such as one for a trial or another user's, is not among them.
clients() {
  local pid own; own="$(config_of $$)"
  for pid in $(pgrep -u "$(id -u)" -x coordboard-clie || true); do
    if { tr '\0' '\n' < "/proc/$pid/cmdline"; } 2>/dev/null | grep -qxE "$1" && [ "$(config_of "$pid" || true)" = "$own" ]; then echo "$pid"; fi
  done
}

# The client that serves, not a connect, wait or mcp beside it. Empty when none runs. After an update from the board these are
# two: the installed client, which started the newer one and waits for it.
client_pids() { clients serve; }
client_pid() { local pids; pids="$(client_pids)"; echo "${pids%%$'\n'*}"; }

# The restart daemon of this user and this home folder.
daemon_runs() { pgrep -u "$(id -u)" -f "$BIN/keep-coordboard-client.sh" >/dev/null; }

install_daemon() {
  mkdir -p "$BIN" "$DATA"
  local acp_path; acp_path="$(dirname "$(command -v claude-agent-acp 2>/dev/null || command -v node)")"
  # CB-4402: the client may start an agent in Auto mode in a Claude cloud session only. Claude Code's own variable is not there when the
  # daemon starts from a shell of the container, so the daemon says it; once a cloud session, it stays one.
  local cloud=""
  if [ "${CLAUDE_CODE_REMOTE:-}" = true ] || grep -qsF 'COORDBOARD_CLOUD_SESSION=1' "$BIN/keep-coordboard-client.sh"; then cloud=" COORDBOARD_CLOUD_SESSION=1"; fi
  local keep; keep="$(mktemp)"
  cat > "$keep" <<DAEMON
#!/usr/bin/env bash
# Keeps coordboard-client serve running (written by coordboard-cloud.sh). One keyring session holds all its starts, so the new
# build of an update can read the sign-in too (CB-4183). The script runs itself again inside that session.
export PATH="$INSTALL_DIR:\$HOME/.local/bin:$acp_path:\$PATH" COORDBOARD_NO_BROWSER=1$cloud
# A .NET SDK of this machine's own stays there for the agents; the client doesn't need it.
[ -d "\$HOME/.dotnet" ] && export PATH="\$PATH:\$HOME/.dotnet:\$HOME/.dotnet/tools" DOTNET_ROOT="\$HOME/.dotnet"
[ -z "\${CLAUDE_CODE_EXECUTABLE:-}" ] && command -v claude >/dev/null && export CLAUDE_CODE_EXECUTABLE="\$(command -v claude)"
cd "\$HOME"
log() { echo "\$(date -u +%FT%TZ) \$*"; }
rest() { sleep "\$1" & wait \$!; } # a stop doesn't have to wait for it

if [ -z "\${COORDBOARD_KEEP_INSIDE:-}" ]; then
  while true; do
    COORDBOARD_KEEP_INSIDE="\$0" dbus-run-session -- sh -c 'exec "\$COORDBOARD_KEEP_INSIDE"' 2>&1 | grep --line-buffered -v dbus-daemon
    log "the keyring session ended; a new one in 10 s"
    rest 10
  done
fi
unset COORDBOARD_KEEP_INSIDE # not for the client and its agents

$(declare -f config_of clients)
# The client, or its helper that starts one: an update and a restart from the board start the next client themselves.
client_here() { [ -n "\$(clients 'serve|update-apply|restart-after')" ]; }
keyring_here() { dbus-send --session --print-reply --dest=org.freedesktop.DBus / org.freedesktop.DBus.NameHasOwner string:org.freedesktop.secrets 2>/dev/null | grep -q 'boolean true'; }
# The keyring stays until the client has stopped.
trap 'for _ in \$(seq 1 25); do client_here || break; sleep 1; done; exit 0' TERM

gnome-keyring-daemon --unlock --components=secrets < "$PASSFILE" >/dev/null 2>&1
for _ in \$(seq 1 20); do keyring_here && break; sleep 0.5; done
while true; do
  if ! client_here; then
    keyring_here || { log "the keyring does not answer"; exit 1; }
    log "starting coordboard-client"
    coordboard-client serve
    log "coordboard-client exited; restarting in 10 s, unless it does so itself"
  fi
  rest 10
done
DAEMON
  DAEMON_CHANGED=0
  if ! cmp -s "$keep" "$BIN/keep-coordboard-client.sh"; then DAEMON_CHANGED=1; cat "$keep" > "$BIN/keep-coordboard-client.sh.new"; mv "$BIN/keep-coordboard-client.sh.new" "$BIN/keep-coordboard-client.sh"; fi
  rm -f "$keep"
  cat > "$BIN/start-coordboard-client-daemon.sh" <<'START'
#!/usr/bin/env bash
# Starts the coordboard-client restart daemon unless it already runs. Safe to call any number of times.
pgrep -u "$(id -u)" -f "$HOME/.local/bin/keep-coordboard-client.sh" >/dev/null && exit 0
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
  # The file from before is kept ($CLAUDE_BEFORE), with the checksum of the file as it is written here: "remove" puts it back.
  python3 - "$HOME/.claude/settings.json" "$BIN/start-coordboard-client-daemon.sh" "$CLAUDE_BEFORE" <<'PY'
import hashlib, json, os, sys
path, cmd, kept = sys.argv[1:4]
before = open(path, "rb").read() if os.path.exists(path) else None
s = json.loads(before) if before else {}
starts = s.setdefault("hooks", {}).setdefault("SessionStart", [])
if not any(h.get("command") == cmd for e in starts for h in e.get("hooks", [])):
    starts.append({"hooks": [{"type": "command", "command": cmd}]})
    after = json.dumps(s, indent=2, ensure_ascii=False).encode()
    if before is not None:
        with open(os.open(kept, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600), "wb") as f: f.write(before)
    elif os.path.exists(kept): os.remove(kept)
    with open(kept + ".sha256", "w") as f: f.write(hashlib.sha256(after).hexdigest())
    with open(path, "wb") as f: f.write(after)
PY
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
  if [ "$INSTALLED" = 0 ] && [ "$DAEMON_CHANGED" = 0 ] && daemon_runs && client_answers 3; then
    if ! cut_off; then say "The client runs already: it was not restarted"; return; fi
    say "The client runs, but its network settings no longer lead to the board: it starts again with this shell's"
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
  if [ -n "$agent" ]; then say "Ready: $agent. The client makes its work folder in ~/projects and starts it when the board has work for it. A repository that is open in this session has nothing to do with it. See '$SELF status'."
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

# The work copy the client makes at the first sign-in: of a repository it started itself, without a remote, and nothing in it yet.
started_by_client() {
  [ -f "$1/.git" ] && [ -z "$(git -C "$1" remote)" ] \
    && [ "$(git -C "$1" log --format=%s HEAD 2>/dev/null)" = "coordboard: workspace created" ]
}

# Puts a work copy of $2 in the place of that one. Only the files "link" itself wrote may be in it (they go along: a person may have
# answered Claude Code's questions there); anything else is somebody's. The new one is made before the old one goes.
replace_started() {
  local folder="$1" from="$2" handle="$3" own file new="$1.new"
  [ ! -e "$new" ] || die "$new is in the way: look at it, then move it away and run this again"
  if [ -n "$(cd "$folder" && find . ! -type d ! -path ./.git ! -path './.mcp.json*' ! -path './.claude/settings.local.json*')" ]; then
    die "$folder has files of its own, so --from can't be used there. Look at them, then move them away, or name another folder with --folder and --from"
  fi
  own="$(git -C "$folder" rev-parse --path-format=absolute --git-common-dir)"
  git -C "$from" worktree add -q -B "agent/$handle" "$new" || die "git could not make a work copy of $from (above). $folder is as it was."
  for file in "$folder"/.mcp.json* "$folder"/.claude/settings.local.json*; do
    [ -e "$file" ] && [ ! -e "$new${file#"$folder"}" ] || continue
    mkdir -p "$(dirname "$new${file#"$folder"}")"
    cp -p "$file" "$new${file#"$folder"}"
  done
  if ! git --git-dir="$own" worktree remove --force "$folder"; then
    git -C "$from" worktree remove --force "$new"
    die "git could not remove $folder (above)"
  fi
  git -C "$from" worktree move "$new" "$folder"
}

cmd_link() {
  local handle="${1:-}"; shift || true
  [[ "$handle" =~ ^[a-z0-9][a-z0-9-]{0,62}$ ]] || die "usage: $SELF link <handle> [--folder DIR | --from REPO_DIR] (--from: only the project's own repository, when the person names it)"
  local folder="" from=""
  while [ $# -gt 0 ]; do case "$1" in --folder) folder="$2"; shift 2;; --from) from="$2"; shift 2;; *) die "unknown option $1";; esac; done
  if [ -z "$folder" ]; then
    local key; key="$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1])).get("project","").lower())' "$CONF/client.json")"
    folder="$HOME/projects/${key:+$key-}$handle"
  fi
  # The client may have made this folder already: --from still has to fill it.
  if [ -n "$from" ] && [ -d "$folder" ] && [ -n "$(ls -A "$folder")" ] && started_by_client "$folder"; then
    say "Putting a worktree of $from for $handle in $folder (branch agent/$handle), in place of the empty one the client made"
    replace_started "$folder" "$from" "$handle"
  elif [ -n "$from" ] && [ -d "$folder" ] && ! git -C "$folder" remote get-url origin >/dev/null 2>&1 && [ -n "$(ls -A "$folder")" ]; then
    die "$folder has files and is not connected to a repository, so --from can't be used there. Look at them, then move the folder away, or name another one with --folder and --from"
  fi
  if [ ! -d "$folder" ] || { [ -n "$from" ] && [ -z "$(ls -A "$folder")" ]; }; then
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
  if daemon_runs; then say "Restart daemon: running"; else say "Restart daemon: not running ($SELF up)"; fi
  [ -n "$(client_pid)" ] || { say "Client: not running"; return 0; }
  local_page
  ! built_here "$INSTALL_DIR" || say "This client was built here from source; '$SELF update' takes the published one as soon as it can be downloaded."
  API_PATH=state api | python3 -c 'import json,sys;d=json.load(sys.stdin);print("Client:", d.get("version"), "on port", d.get("port"));[print("  agent", a.get("handle"), "-", a.get("status","")) for a in d.get("agents",[])]' 2>/dev/null || true
  API_PATH=setup api | python3 -c 'import json,sys;d=json.load(sys.stdin);print("Board:", d.get("server") or "-", "| project:", d.get("project") or "-", "| device:", d.get("deviceStatus") or "not enrolled")' 2>/dev/null || true
  API_PATH=logs api | python3 -c '
import json,sys
d=json.load(sys.stdin); items=d if isinstance(d,list) else d.get("items",[])
push=[e for e in items if e.get("kind")=="push" and ("connected" in e.get("message","") or "disconnect" in e.get("message","") or "reconnect" in e.get("message",""))]
print("Push:", (push[-1]["at"][:19]+" "+push[-1]["message"]) if push else "no connection event yet")' 2>/dev/null || true
  curl -s -o /dev/null --max-time 10 "${SERVER_CHECK:-$DEFAULT_SERVER}/health" || say "Note: ${SERVER_CHECK:-$DEFAULT_SERVER} is not reachable: allow its host in the session's network settings."
}

# Besides the heartbeat: a client whose network settings no longer lead to the board, while this shell's do, is started again
# with this shell's, after three such looks in a row. When the board itself is away, both fail and nothing is restarted.
cmd_keepalive() {
  local end=$(( $(date +%s) + ${1:-7080} )) cut_off=0 board
  while [ "$(date +%s)" -lt "$end" ]; do
    "$BIN/start-coordboard-client-daemon.sh" >/dev/null 2>&1 || true
    board=-
    if [ -n "$(client_pid)" ]; then
      if reaches_board "$(network_of "$(client_pid)")"; then board=reached; cut_off=0
      elif reaches_board "$(network_of self)"; then board=cut-off; cut_off=$((cut_off + 1))
      else board=away; cut_off=0; fi
    fi
    echo "$(date -u +%FT%TZ) up=$(cut -d' ' -f1 /proc/uptime)s client=$([ -n "$(client_pid)" ] && echo up || echo down) board=$board" >> "$DATA/heartbeat.log"
    if [ "$cut_off" -ge 3 ]; then
      echo "$(date -u +%FT%TZ) the client's network settings no longer lead to the board: restarting it with this shell's" >> "$DATA/heartbeat.log"
      NETWORK_CHOSEN=0; restart_daemon; cut_off=0
    fi
    sleep "${COORDBOARD_KEEPALIVE_SECONDS:-60}"
  done
}

restart_client() { local pid; for pid in $(client_pids); do kill "$pid" 2>/dev/null || true; done; }

# Ends the restart daemon and the client, and the keyring session with them.
stop_daemon() {
  pkill -u "$(id -u)" -f "$BIN/keep-coordboard-client.sh" 2>/dev/null || true
  restart_client
  # The old daemon ends after its client; the starter would take one that still ends for a running one.
  for _ in $(seq 1 60); do [ -z "$(client_pid)" ] && ! daemon_runs && break; sleep 0.5; done
}

# A daemon started from an older script keeps its old settings: replace it (the client restarts with the new one).
restart_daemon() {
  choose_network
  stop_daemon
  (use_network "$NETWORK"; "$BIN/start-coordboard-client-daemon.sh")
}

# The proxy variables a process was started with ("self": this shell), one NAME=value per line. They may hold a password:
# never printed.
PROXY_NAMES='HTTPS_PROXY|https_proxy|HTTP_PROXY|http_proxy|ALL_PROXY|all_proxy|NO_PROXY|no_proxy'
network_of() {
  if [ "$1" = self ]; then env; else { tr '\0' '\n' < "/proc/$1/environ"; } 2>/dev/null || true; fi | grep -E "^($PROXY_NAMES)=" || true
}
use_network() {
  local line
  unset ${PROXY_NAMES//|/ }
  while IFS= read -r line; do [ -z "$line" ] || export "${line?}"; done <<< "$1"
}
reaches_board() {
  local server; server="$(conf_value server)"
  (use_network "$1"; curl -s -o /dev/null --max-time 10 "${server:-$DEFAULT_SERVER}/health")
}

# The client runs with settings that don't lead to the board while this shell's do.
cut_off() {
  local pid; pid="$(client_pid)"
  [ -n "$pid" ] && ! reaches_board "$(network_of "$pid")" && reaches_board "$(network_of self)"
}

# The network settings the client starts with. An agent's own run can have a proxy that ends with the run, and an agent may
# run "update": so the running client's settings are kept while they lead to the board, and this shell's are taken only when
# they don't. When neither does (the board is away), the running client's stay. Chosen once, before the client is stopped: when
# a new client is taken back, the one before it may be gone already. A client without a proxy has an empty NETWORK.
NETWORK=""; NETWORK_CHOSEN=0
choose_network() {
  local pid; [ "$NETWORK_CHOSEN" = 0 ] || return 0
  NETWORK_CHOSEN=1; NETWORK="$(network_of self)"; pid="$(client_pid)"
  [ -n "$pid" ] || return 0
  if reaches_board "$(network_of "$pid")" || ! reaches_board "$NETWORK"; then NETWORK="$(network_of "$pid")"; fi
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
  while [ $# -gt 0 ]; do case "$1" in --server) server="$2"; shift 2;; --project) project="$2"; shift 2;; --from-source) FROM_SOURCE=1; shift;; *) die "unknown option $1";; esac; done
  UP_OPTIONS="${server:+ --server $server}${project:+ --project $project}"
  no_client_of_its_own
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
    say "Client running. Next: $SELF up$([ "$REFUSED" = 0 ] || echo " --from-source") --project KEY (or $SELF signin if already set)."
  fi
}

# --- remove (CB-4428): takes away what "up" and the client put here, and nothing else.

# This script set up the client here: its restart daemon says so, or what an interrupted "remove" left, which deletes the daemon
# before this script's kept copy. A client that somebody installed another way is not this script's to remove.
set_up_here() {
  grep -qsF 'written by coordboard-cloud.sh' "$BIN/keep-coordboard-client.sh" || { [ -s "$PASSFILE" ] && [ -f "$BIN/coordboard-cloud.sh" ]; }
}

# This command was started by the client itself (an agent's run): stopping the client would end it halfway.
started_by_the_client() {
  local pid=$$ own; own=" $(client_pids | tr '\n' ' ') "
  while [ "${pid:-0}" -gt 1 ]; do
    case "$own" in *" $pid "*) return 0;; esac
    pid="$(awk '/^PPid:/ { print $2 }' "/proc/$pid/status" 2>/dev/null || true)"
  done
  return 1
}

# Clients of this home folder that are not this script's (their own client.json). Asked once this script's have ended.
other_clients() {
  local pid
  for pid in $(pgrep -u "$(id -u)" -x coordboard-clie || true); do
    if { tr '\0' '\n' < "/proc/$pid/environ"; } 2>/dev/null | grep -qxF "HOME=$HOME"; then echo "$pid"; fi
  done
}
used_by_another() {
  local pid
  for pid in $(other_clients); do
    if [[ "$(readlink "/proc/$pid/exe" 2>/dev/null || true)" == "$1"/* ]] || { tr '\0' '\n' < "/proc/$pid/cmdline"; } 2>/dev/null | grep -qF "$1/"; then return 0; fi
  done
  return 1
}

# What is there to delete, one path per line; the kept copy of this script is not among them, it goes last. A folder with another
# name counts only with the install's marker: "coordboard-client" can also lie in a folder of tools (~/.dotnet/tools).
program_folders() {
  local dir
  for dir in "$INSTALL_DIR" "$INSTALL_DIR.previous" "$INSTALL_DIR.new" "$(dirname "$INSTALL_DIR")"/coordboard-cb-client-*; do
    case "${dir##*/}" in
      coordboard-client|coordboard-client.previous|coordboard-client.new|coordboard-cb-client-*) [ ! -f "$dir/coordboard-client" ] || echo "$dir";;
      *) [ ! -f "$dir/$MARKER" ] || echo "$dir";;
    esac
  done
}
launchers() {
  local file
  case "$(readlink "$BIN/coordboard-client" 2>/dev/null || true)" in "$INSTALL_DIR"/*|*/coordboard-cb-client-*/*) echo "$BIN/coordboard-client";; esac
  for file in "$BIN/coordboard" "$BIN/cb"; do
    ! { grep -qsF 'launcher for coordboard-client' "$file" && grep -qsF "$INSTALL_DIR/" "$file"; } || echo "$file"
  done
  for file in "$BIN/start-coordboard-client-daemon.sh" "$BIN/keep-coordboard-client.sh"; do [ ! -f "$file" ] || echo "$file"; done
}
skill_folders() {
  local dir
  for dir in "$HOME/.claude/skills/board-connect" "$HOME/.kilo/skills/board-connect" "$HOME/.gemini/antigravity/skills/board-connect"; do
    ! grep -qsF coordboard-client "$dir/SKILL.md" || echo "$dir"
  done
}
start_up_files() {
  local file
  for file in "$HOME/.bashrc" "$HOME/.profile" "$HOME/.claude/settings.json"; do
    ! grep -qsF start-coordboard-client-daemon.sh "$file" || echo "$file"
  done
}

# The folders the agents work in, from client.json, and the client's own work copies of repositories. They are never deleted.
work_folders() {
  python3 - "$CONF/client.json" "$DATA/worktrees" <<'PY'
import json, os, sys
try: c = json.load(open(sys.argv[1]))
except (OSError, ValueError): c = {}
seen = []
for p in [c] + list(c.get("projects") or []):
    seen += [(a or {}).get("workDir") for a in (p.get("agents") or {}).values()]
seen += [c.get("worktreesRoot"), sys.argv[2] if os.path.isdir(sys.argv[2]) and os.listdir(sys.argv[2]) else None]
for folder in dict.fromkeys(f for f in seen if f and os.path.isdir(f)): print(folder)
PY
}

# Signs this computer out on the board: the running client asks for it, as the person who signed in. Sets BOARD to one line per
# project, "done" or "open" and what to say. A client that is stopped is started for it; one too old for it, or without the board,
# leaves it to the person.
leave_board() {
  local answer=""
  if [ -n "$(conf_value deviceId)" ] || grep -qs '"deviceId": *"' "$CONF/client.json"; then
    [ -n "$(client_pid)" ] || [ ! -x "$BIN/start-coordboard-client-daemon.sh" ] || "$BIN/start-coordboard-client-daemon.sh" || true
    if client_answers "${COORDBOARD_START_SECONDS:-30}"; then
      answer="$({ local_page && API_PATH=projects/sign-out api -X POST --max-time 60; } 2>/dev/null)" || answer=""
    fi
  fi
  BOARD="$(python3 - "$CONF/client.json" "$answer" "$DEFAULT_SERVER" <<'PY'
import json, sys
def read(load):
    try: return load()
    except (OSError, ValueError): return None
c = read(lambda: json.load(open(sys.argv[1]))) or {}
answers = read(lambda: json.loads(sys.argv[2]))
answers = {a.get("project"): a for a in answers} if isinstance(answers, list) else {}
for p in [c] + list(c.get("projects") or []):
    if not p.get("project") or not p.get("deviceId"): continue
    server = (p.get("server") or "").rstrip("/")
    page = p.get("boardWebUrl") or c.get("boardWebUrl") or ("https://app.coordboard.com" if server == sys.argv[3] else server)
    a = answers.get(p["project"]) or {"why": "the client could not ask the board"}
    if a.get("done"): print("done Signed out on the board (project %s)" % p["project"])
    else: print("open This computer is still on the board in project %s: %s. Remove it there: open %s, project %s, page Devices, and press Revoke at \"%s\"."
                % (p["project"], a.get("why"), page.rstrip("/"), p["project"], p.get("deviceName") or "this computer"))
PY
)"
}

# Takes our line out of the shell's start-up files and our hook out of Claude Code's settings. Every other byte stays: Claude's file
# is put back as it was before "up" when nobody has changed it since, else only our hook goes, in the file's own layout.
remove_triggers() {
  python3 - "$HOME" "$BIN/start-coordboard-client-daemon.sh" "$CLAUDE_BEFORE" <<'PY'
import hashlib, json, os, shutil, sys
home, cmd, kept = sys.argv[1:4]

def put(path, data):
    path = os.path.realpath(path)
    with open(path + ".coordboard-new", "wb") as f: f.write(data)
    shutil.copymode(path, path + ".coordboard-new")
    os.replace(path + ".coordboard-new", path)

def read(path):
    try:
        with open(path, "rb") as f: return f.read()
    except FileNotFoundError: return None

START = b'[ -x "$HOME/.local/bin/start-coordboard-client-daemon.sh" ]'
END = b"# keep coordboard-client running"
for name in (".bashrc", ".profile"):
    path = os.path.join(home, name); old = read(path)
    if old is None: continue
    new = b"".join(l for l in old.splitlines(True) if not (l.startswith(START) and l.rstrip(b"\r\n").endswith(END)))
    if new == old: continue
    if new: put(path, new)
    else: os.remove(path)  # "up" made it: it held our line only

path = os.path.join(home, ".claude", "settings.json"); old = read(path)
if old is None or cmd.encode() not in old: sys.exit()
written = read(kept + ".sha256")
if written is not None and written.decode().strip() == hashlib.sha256(old).hexdigest():
    before = read(kept)
    if before is None: os.remove(path)
    else: put(path, before)
    sys.exit()
try:
    text = old.decode(); s = json.loads(text)
    layout = next(((i, a, e) for i in (2, 4, "\t", None) for a in (False, True) for e in ("", "\n")
                   if json.dumps(s, indent=i, ensure_ascii=a) + e == text), (2, False, "\n" if text.endswith("\n") else ""))
    groups = s["hooks"]["SessionStart"]
    for g in groups[:]:
        ours = [h for h in g.get("hooks", []) if h.get("command") == cmd]
        if not ours: continue
        g["hooks"] = [h for h in g["hooks"] if h.get("command") != cmd]
        if not g["hooks"]: groups.remove(g)
    if not groups: del s["hooks"]["SessionStart"]
    if not s["hooks"]: del s["hooks"]
except (ValueError, KeyError, TypeError, AttributeError):
    sys.exit("error: %s can't be read as Claude Code's settings: take the SessionStart hook with %s out by hand" % (path, cmd))
if s: put(path, (json.dumps(s, indent=layout[0], ensure_ascii=layout[1]) + layout[2]).encode())
else: os.remove(path)
PY
}

# Takes the client's keys out of the keyring, in a session of its own (the client's has ended). The keyring goes too when nothing
# else is in it. Otherwise it stays with its password file, because nobody could open it without: KEYRING_KEPT then says why.
clear_keyring() {
  local rings="$HOME/.local/share/keyrings" answer; KEYRING_KEPT=""
  [ -f "$rings/login.keyring" ] || return 0
  if [ -n "$(other_clients)" ]; then KEYRING_KEPT="another coordboard-client uses it"; return; fi
  answer="$(timeout 60 dbus-run-session -- bash -s "$PASSFILE" 2>/dev/null <<'KEYS' || true
gnome-keyring-daemon --unlock --components=secrets < "$1" > /dev/null 2>&1
for _ in $(seq 1 20); do
  dbus-send --session --print-reply --dest=org.freedesktop.DBus / org.freedesktop.DBus.NameHasOwner string:org.freedesktop.secrets 2>/dev/null | grep -q 'boolean true' && break
  sleep 0.5
done
login=/org/freedesktop/secrets/collection/login
ask() { dbus-send --session --print-reply --dest=org.freedesktop.secrets "$login" org.freedesktop.DBus.Properties.Get string:org.freedesktop.Secret.Collection "string:$1" < /dev/null; }
ask Locked | grep -q 'boolean false' || { echo closed; exit; }
secret-tool clear service coordboard < /dev/null
items="$(ask Items)" || { echo closed; exit; }
case "$items" in *"object path"*) echo others;; *array*) echo empty;; *) echo closed;; esac
KEYS
)"
  case "$answer" in
    *empty)
      rm -f "$rings/login.keyring"
      if ! ls "$rings"/*.keyring >/dev/null 2>&1; then rm -f "$rings/user.keystore" "$rings/default"; rmdir "$rings" 2>/dev/null || true; fi;;
    *others) KEYRING_KEPT="other programs keep passwords in it; the client's are gone";;
    *) KEYRING_KEPT="it could not be opened, so the client's keys are still in it";;
  esac
  # The keyring's sockets: it leaves their folders behind each time it ends.
  for _ in $(seq 1 10); do pgrep -u "$(id -u)" -x gnome-keyring-d >/dev/null || break; sleep 0.5; done
  if ! pgrep -u "$(id -u)" -x gnome-keyring-d >/dev/null; then
    local dir
    for dir in "$HOME/.cache"/keyring-??????; do [ ! -d "$dir" ] || { rm -f "$dir/control"; rmdir "$dir" 2>/dev/null || true; }; done
  fi
}

# Ends the heartbeat of this home folder: it would start the daemon again.
end_keepalive() {
  local pid own; own="$(config_of $$)"
  for pid in $(pgrep -u "$(id -u)" -f 'coordboard-cloud\.sh keepalive' || true); do
    if [ "$pid" != $$ ] && [ "$(config_of "$pid" || true)" = "$own" ]; then kill "$pid" 2>/dev/null || true; fi
  done
}

cmd_remove() {
  local yes=0 link line path answer folders programs starts skills own_launchers kept=()
  while [ $# -gt 0 ]; do case "$1" in --yes|-y) yes=1;; *) die "unknown option $1";; esac; shift; done
  if ! set_up_here; then say "Nothing to remove: coordboard-cloud.sh has set up no client on this computer."; return; fi
  link="$(readlink "$BIN/coordboard-client" 2>/dev/null || true)"
  # "up" may have had COORDBOARD_INSTALL_DIR: its link says where the client is.
  if [ -z "${COORDBOARD_INSTALL_DIR:-}" ] && [ -f "${link%/*}/$MARKER" ]; then INSTALL_DIR="${link%/*}"; fi
  ! started_by_the_client || die "this shell was started by the client, for one of its agents: removing the client would end it halfway. Run '$SELF remove' in a terminal or session of your own. Nothing was changed."

  folders="$(work_folders)"; programs="$(program_folders)"; starts="$(start_up_files)"; skills="$(skill_folders)"; own_launchers="$(launchers)"
  while IFS= read -r path; do
    [ -n "$path" ] || continue
    while IFS= read -r line; do
      case "$(readlink -m "$path")/" in
        "$(readlink -m "$DATA/worktrees")"/*) ;;
        "$(readlink -m "${line:-$CONF}")"/*) die "a work folder is inside a folder that would be deleted: $path. Move it away first. Nothing was changed.";;
      esac
    done <<< "$CONF"$'\n'"$DATA"$'\n'"$HOME/.local/share/coordboard-cb"$'\n'"$programs"$'\n'"$skills"
  done <<< "$folders"

  say "This takes coordboard off this computer:"
  echo "  the client and its restart service are stopped, and the work its agents are doing right now ends"
  while IFS= read -r line; do [ -z "$line" ] || echo "  $line"; done <<< "$(python3 -c '
import json,sys
c=json.load(open(sys.argv[1]))
for p in [c]+list(c.get("projects") or []):
    if p.get("project") and p.get("deviceId"): print("this computer is signed out on the board: project %s on %s" % (p["project"],p.get("server")))' "$CONF/client.json" 2>/dev/null || true)"
  while IFS= read -r path; do [ -z "$path" ] || echo "  deleted: $path ($(du -sh "$path" 2>/dev/null | cut -f1))"; done <<< "$programs"
  for path in "$CONF" "$DATA" "$HOME/.local/share/coordboard-cb"; do [ ! -d "$path" ] || echo "  deleted: $path (settings, sign-in and logs)"; done
  while IFS= read -r path; do [ -z "$path" ] || echo "  deleted: $path"; done <<< "$own_launchers"$'\n'"$skills"$'\n'"$BIN/coordboard-cloud.sh"
  while IFS= read -r path; do [ -z "$path" ] || echo "  only our start-up line or hook is taken out: $path"; done <<< "$starts"
  while IFS= read -r path; do [ -z "$path" ] || echo "  KEPT, with everything in it: $path (work folder)"; done <<< "$folders"

  if [ "$yes" = 0 ]; then
    printf 'Remove it? Type yes: '
    answer=""; IFS= read -r answer || { echo; die "nobody answered. Nothing was changed. In a script or an agent's shell, run it with --yes once the person has said yes: $SELF remove --yes"; }
    case "$answer" in y|Y|yes|Yes|YES) ;; *) say "Nothing was changed."; return;; esac
  fi

  leave_board
  # First everything that would start the client again, then the client.
  remove_triggers || kept+=("the hook in $HOME/.claude/settings.json: take it out by hand (above)")
  rm -f "$BIN/start-coordboard-client-daemon.sh"
  end_keepalive
  stop_daemon
  if [ -n "$(client_pid)" ] || daemon_runs; then die "the client has not ended yet. Its files are still here: run '$SELF remove' again in a minute"; fi
  # The connections of agents' apps to it (mcp, wait).
  for line in $(clients '.*'); do kill "$line" 2>/dev/null || true; done
  for _ in $(seq 1 20); do [ -n "$(clients '.*')" ] || break; sleep 0.5; done
  clear_keyring

  while IFS= read -r path; do
    [ -n "$path" ] || continue
    if used_by_another "$path"; then kept+=("$path: another coordboard-client runs from it"); else rm -rf "$path"; fi
  done <<< "$programs"
  while IFS= read -r path; do [ -z "$path" ] || rm -rf "$path"; done <<< "$skills"
  rm -rf "$HOME/.local/share/coordboard-cb"
  if [ -d "$DATA" ]; then
    find "$DATA" -mindepth 1 -maxdepth 1 ! -name worktrees -exec rm -rf {} +
    rmdir "$DATA/worktrees" "$DATA" 2>/dev/null || rmdir "$DATA" 2>/dev/null || true
  fi
  while IFS= read -r path; do [ -z "$path" ] || rm -f "$path"; done <<< "$own_launchers"
  if [ -n "$KEYRING_KEPT" ]; then
    find "$CONF" -mindepth 1 -maxdepth 1 ! -name "$(basename "$PASSFILE")" -exec rm -rf {} +
    kept+=("the keyring in $HOME/.local/share/keyrings: $KEYRING_KEPT. Its password is in $PASSFILE")
  else
    rm -rf "$CONF"
  fi
  rm -f "$BIN/coordboard-cloud.sh"

  say "coordboard is removed from this computer."
  while IFS= read -r line; do [ -z "$line" ] || echo "  ${line#* }"; done <<< "$BOARD"
  while IFS= read -r path; do [ -z "$path" ] || echo "  Kept: $path (work folder)"; done <<< "$folders"
  for line in ${kept[@]+"${kept[@]}"}; do echo "  Kept: $line"; done
  echo "  Its agents stay on the board's Team page: retire them there if nobody needs them any more."
  echo "  Not removed, because other programs may use them: Node.js packages (claude-agent-acp) and system packages (gnome-keyring, libsecret-tools, dbus)."
}

# Takes the release's own copy of this script first, when it has one, and goes on with that.
cmd_update() {
  no_client_of_its_own
  latest_release
  if [ -n "$(checksum_of coordboard-cloud.sh)" ]; then
    fetch_checked coordboard-cloud.sh
    mkdir -p "$BIN"
    install -m 755 "$WORK/coordboard-cloud.sh" "$BIN/coordboard-cloud.sh.new"
    mv "$BIN/coordboard-cloud.sh.new" "$BIN/coordboard-cloud.sh"
    rm -rf "$WORK"
    exec "$BIN/coordboard-cloud.sh" up
  fi
  rm -rf "$WORK"; WORK=""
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
  stop) stop_daemon; say "Stopped";;
  remove) shift; cmd_remove "$@";;
  *) sed -n '2,25p' "$SCRIPT_PATH" | sed 's/^# \{0,1\}//'; exit 1;;
esac
