#!/usr/bin/env bash
# CB-3676: the new cloud script with GitHub's own build of the branch, on an empty home folder, in a process space of its own
# (this machine's client is not visible there), on another port. It shows a real short code of the live board and lets it
# run out: nobody approves it, so no computer and no agent is made. Usage: trial.sh <zip of linux-x64> <sha of the commit>
set -u
ZIP="$1"
if [ "${INSIDE:-}" != 1 ]; then exec unshare --pid --fork --kill-child --mount-proc env INSIDE=1 bash "$0" "$@"; fi
[ "$(ps -e -o pid= | wc -l)" -lt 10 ] || { echo "refused: no process space of its own"; exit 1; }
W=$(mktemp -d /tmp/cc2-3676-home.XXXX)
H="$W/home"; WWW="$W/www"
SCRIPT=$GITHUB_WORKSPACE/deploy/cloud-session/coordboard-cloud.sh
NODE=$(dirname "$(command -v node)")
mkdir -p "$H/.config/coordboard" "$W/unpacked"
echo '{"port": 17793}' > "$H/.config/coordboard/client.json"

# A release server of our own: the published 1.3.0 doesn't have this change.
python3 -I -m zipfile -e "$ZIP" "$W/unpacked"
chmod +x "$W/unpacked/coordboard-client"
V=$("$W/unpacked/coordboard-client" --version | head -1 | cut -d+ -f1)
echo "== the build says $("$W/unpacked/coordboard-client" --version | head -1)"
D="$WWW/releases/download/v$V"; mkdir -p "$D"
cp "$ZIP" "$D/coordboard-client-$V-linux-x64.zip"; cp "$SCRIPT" "$D/"
(cd "$D" && sha256sum ./*.zip coordboard-cloud.sh | sed 's# \./# #' > SHA256SUMS.txt)
cat > "$W/server.py" <<PY
import http.server, os
class S(http.server.SimpleHTTPRequestHandler):
    def log_message(self, *a): pass
    def go(self):
        if self.path != "/releases/latest": return False
        self.send_response(302); self.send_header("Location", "http://127.0.0.1:17794/releases/tag/v$V"); self.end_headers(); return True
    def do_HEAD(self): self.go() or super().do_HEAD()
    def do_GET(self): self.go() or super().do_GET()
os.chdir("$WWW"); http.server.ThreadingHTTPServer(("127.0.0.1", 17794), S).serve_forever()
PY
python3 "$W/server.py" & sleep 1

run() {
  env -i HOME="$H" PATH="$NODE:/usr/local/bin:/usr/bin:/bin" HTTPS_PROXY="${HTTPS_PROXY:-}" https_proxy="${https_proxy:-${HTTPS_PROXY:-}}" \
    NO_PROXY=127.0.0.1,localhost no_proxy=127.0.0.1,localhost SSL_CERT_FILE="${SSL_CERT_FILE:-}" CURL_CA_BUNDLE="${CURL_CA_BUNDLE:-}" \
    NODE_EXTRA_CA_CERTS="${NODE_EXTRA_CA_CERTS:-}" COORDBOARD_CLIENT_REPO=http://127.0.0.1:17794 COORDBOARD_WAIT_SECONDS=8 bash "$@" < /dev/null
}
masked() { sed -E 's/[A-Z0-9]{4}(-[A-Z0-9]{4})+/XXXX-XXXX-XXXX/g; s/(user_code=)[^ &]*/\1XXXX/g; s/(auth\?t=)[^ ]*/\1.../g'; }
timed() { local s r; s=$(date +%s); "$@" > "$W/out" 2>&1; r=$?; masked < "$W/out"; echo "-- exit $r, $(( $(date +%s) - s )) s"; }
codes() { grep -oE 'Enter this code: .*' "$W/out" | sha256sum | cut -c1-12; }
KEPT="$H/.local/bin/coordboard-cloud.sh"

echo "== 1 up on an empty home"; timed run "$SCRIPT" up --project CB3676TRY; first=$(codes)
echo "== 2 signin --wait, nobody approves"; timed run "$KEPT" signin --wait; again=$(codes)
[ "$first" = "$again" ] && echo "same code both times" || echo "ANOTHER code the second time"
echo "== 3 what is left running beside the client"; pgrep -af coordboard-client | grep -v keep- | grep -vw serve | masked || echo "nothing"
echo "== 4 the browser way on request"; timed run "$KEPT" signin --browser | sed -E 's/(code_challenge|state|nonce)=[^&]*/\1=.../g'
echo "== 5 status"; timed run "$KEPT" status
echo "== 6 is a code in a file of the home folder"; grep -rlE 'Enter this code|user_code=' "$H" 2>/dev/null | grep -v 'coordboard-client/\|coordboard-cloud.sh' || echo "no"
rm -rf "$W"
echo "== done"
