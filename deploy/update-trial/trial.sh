#!/usr/bin/env bash
# Trial of CB-3627 (from CB-3659): trial.ps1 for macOS and Linux, tool or program folder (OLD_EXE). Cases: good, cant-serve, hangs, gone (cant-serve, and the old command is taken away).
set -uo pipefail
CASE=$1; HERE=$(cd "$(dirname "$0")" && pwd); T=$(mktemp -d); T=$(cd "$T" && pwd -P)
OLD="${OLD_EXE:-$HOME/.dotnet/tools/coordboard-client}"; LOG=$T/board.log; OUT=$T/client.out; FAILED=0; touch "$LOG" "$OUT"
say() { echo "$(date -u +%H:%M:%S) $*"; }
check() { if [ "$1" = 0 ]; then say "ok    $2"; else FAILED=1; say "FAIL  $2"; fi; }
owner() { lsof -nP -t -iTCP:"$PORT" -sTCP:LISTEN 2>/dev/null | head -1; }
waitfor() { local until=$(( $(date +%s) + $1 )); shift; while [ "$(date +%s)" -lt $until ]; do "$@" > /dev/null 2>&1 && return 0; sleep 0.5; done; return 1; }
finish() {
  echo '--- client'; grep -v 'local UI' "$OUT" | tail -15
  echo '--- update log'; cat "${SET:-/none}/client-update.log" 2>/dev/null
  echo '--- pointer'; cat "${SET:-/none}/client-build.json" 2>/dev/null
  echo; echo '--- actions'; grep -E '^POST .*/actions' "$LOG" | cut -c1-900
  echo '--- processes'; ps -axo pid,ppid,command | grep -iE 'coordboard|client-real' | grep -vE 'grep|trial.sh' | cut -c1-200
  [ $FAILED = 0 ] && echo "PASSED ($CASE)"; exit $FAILED
}
need() { check "$1" "$2"; [ "$1" = 0 ] || finish; }
mkdir "$T/new" "$T/offered"; (cd "$T/new" && unzip -q "$NEW_ZIP"); ls "$T/new" | head -5
NEW=$("$T/new/coordboard-client" --version | tr -d '\r\n'); OLDV=$("$OLD" --version | tr -d '\r\n')
if [ "$CASE" != good ]; then
  mv "$T/new/coordboard-client" "$T/new/client-real"
  cat > "$T/new/coordboard-client" <<'S'
#!/bin/sh
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
case "$1" in --version|update-apply) exec "$here/client-real" "$@";; esac
[ -f "$here/hang" ] && exec sleep 100000
echo "this build is broken on purpose" >&2; exit 1
S
  chmod +x "$T/new/coordboard-client"; [ "$CASE" = hangs ] && touch "$T/new/hang"
fi
ZIP="$T/offered/new.zip"; (cd "$T/new" && zip -qry "$ZIP" .)
python3 - "$ZIP" "$NEW" "$RID" "$T/offered/latest.json" <<'P'
import hashlib, json, os, sys
z, v, rid, out = sys.argv[1:]
json.dump({"version": v, "builds": [{"os": rid, "file": "new.zip", "size": os.path.getsize(z), "sha256": hashlib.sha256(open(z, "rb").read()).hexdigest()}]}, open(out, "w"))
P
python3 "$HERE/board.py" 5099 "$T/offered" "$LOG" & sleep 1
say "case '$CASE' on $(uname -s): $OLDV -> $NEW"
nohup "$OLD" connect --server http://127.0.0.1:5099 --project TST --code > "$OUT" 2>&1 &
waitfor 90 grep -q 'Signed in to project TST' "$OUT"; need $? 'the old client signed in and enrolled this computer'
PORT=$(sed -nE 's/.*listening on http:\/\/127\.0\.0\.1:([0-9]+).*/\1/p' "$OUT" | head -1)
SET=""; for d in "$HOME/Library/Application Support/coordboard" "$HOME/.config/coordboard"; do [ -f "$d/client.json" ] && SET=$d; done
kill "$(owner)"; gone() { [ -z "$(owner)" ]; }; waitfor 30 gone; need $? 'stopped it'
mkdir "$T/work"; git init -q "$T/work"
python3 - "$SET/client.json" "$T/work" <<'P'
import json, sys
p = sys.argv[1]; c = json.load(open(p, encoding="utf-8-sig")); c["agents"] = {"trial-agent": {"workDir": sys.argv[2], "app": "codex"}}; json.dump(c, open(p, "w"), indent=2)
P
nohup "$OLD" serve > "$OUT" 2>&1 &
runs() { [ -n "$(owner)" ]; }; waitfor 60 runs; need $? 'the old client runs'
BEFORE=$(owner); say "pid $BEFORE, $(ps -o command= -p "$BEFORE")"
waitfor 30 grep -q 'Open the local UI: ' "$OUT"; need $? 'it printed the link to its page'
link() { sed -nE 's/.*Open the local UI: ([^ ]+).*/\1/p' "$1" | tail -1; }
export TRIAL_LINK; TRIAL_LINK=$(link "$OUT")
if [ "$CASE" = gone ]; then mv "$OLD" "$OLD.aside"; export TRIAL_WAIT=45000; say 'the old command is gone'; fi
node "$HERE/press.mjs" "$T/press.json"
python3 - "$T/press.json" <<'P'
import json, sys
r = json.load(open(sys.argv[1])); print("pressed", r["pressedAt"], "| the page said it", r["endedAt"], "|", r["pageSays"], "| version after:", (r["after"] or {}).get("version"), "| agents:", [a["handle"] for a in (r["after"] or {}).get("agents", [])], "| signed in:", ((r["after"] or {}).get("device") or {}).get("signedIn"))
P
UL="$SET/client-update.log"
reason() { python3 -c 'import json,sys; print((json.load(open(sys.argv[1]))["lastUpdate"] or {}).get(sys.argv[2]) or "")' "$SET/client-build.json" "$1"; }
told() { grep -cE '^POST .*/actions .*"action":"client.update"' "$LOG"; }
if [ "$CASE" = gone ]; then
  waitfor 30 grep -qE 'the board (knows|was not told)' "$UL"; check $? 'the update log says whether the board knows'
  gone; check $? 'no client runs'
  R=$(reason reason); say "the reason: $R"; TYPED=${R##*Start it by hand: }
  [ "$TYPED" != "$R" ]; check $? 'the reason has the command to type'
  case "$R" in *"$HOME"*) check 1 'the reason names no home folder';; *) check 0 'the reason names no home folder';; esac
  [ "$(told)" = 1 ] && grep -E '"action":"client.update"' "$LOG" | grep -q 'Start it by hand'; check $? 'the board was told once, with the command'
  mv "$OLD.aside" "$OLD"; export PATH="$HOME/.dotnet/tools:$PATH"; : > "$OUT"; say "typed: $TYPED"
  nohup bash -c "$TYPED" > "$OUT" 2>&1 &
  waitfor 60 runs; check $? 'the typed command starts the client'
  waitfor 30 grep -q 'Open the local UI: ' "$OUT"; TRIAL_LINK=$(link "$OUT")
  P=$(node "$HERE/look.mjs"); say "the page: $P"
  case "$P" in *"$R"*) check 0 'the page names that reason';; *) check 1 'the page names that reason';; esac
  sleep 35; [ "$(told)" = 1 ]; check $? 'the board has it once'
  finish
fi
again() { local o; o=$(owner); [ -n "$o" ] && [ "$o" != "$BEFORE" ]; }
waitfor 60 again; check $? 'a client runs again without help'
A=$(owner); [ -n "$A" ] && say "now running: pid $A, $(ps -o command= -p "$A")"
V=$(python3 -c 'import json,sys; print((json.load(open(sys.argv[1]))["after"] or {}).get("version"))' "$T/press.json")
WANT=$([ "$CASE" = good ] && echo "$NEW" || echo "$OLDV"); [ "$V" = "$WANT" ]; check $? "it is $WANT ($V)"
O=$(reason outcome); say "recorded: $O, $(reason reason)"
[ "$O" = "$([ "$CASE" = good ] && echo updated || echo rolled_back)" ]; check $? 'recorded as expected'
if [ "$CASE" != good ]; then
  waitfor 30 grep -q 'the previous build runs again' "$UL"; check $? 'the update log says that the previous build runs again'
  left() { ! pgrep -f 'coordboard-cb-client-' > /dev/null; }; waitfor 30 left; check $? 'nothing of the failed build runs on'
fi
sleep 35; [ "$(told)" = 1 ]; check $? "the board was told once ($(told))"
[ "$(grep -c '^POST .*/devices/enroll' "$LOG")" = 1 ]; check $? 'it enrolled once'
finish
