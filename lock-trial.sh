#!/usr/bin/env bash
# CB-4402: does Claude Code's own lock for shell commands work in this cloud session, and do git and downloads go on working in it?
# It takes about a minute. Claude Code runs here with a stand-in for the model on 127.0.0.1: no sign-in is used, nothing is sent
# to Anthropic. It works in a new folder of its own in the home folder and removes it at the end. It installs two packages
# (bubblewrap, socat) and changes no setting. It pushes nothing: the only push goes to a repository inside its own folder.
set -u
command -v claude >/dev/null || { echo "claude is not on PATH"; exit 1; }
if ! command -v bwrap >/dev/null || ! command -v socat >/dev/null; then
  { apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq bubblewrap socat; } >/dev/null 2>&1 || echo "could not install bubblewrap and socat"
fi
T="$(mktemp -d "$HOME/cb4402-trial.XXXXXX")"
trap 'kill $(jobs -p) 2>/dev/null; rm -rf "$T"' EXIT
mkdir -p "$T/ws" "$T/outside" "$T/hooks"
echo x > "$T/outside/there.txt"; echo x > "$T/hooks/there.txt"
printf '#!/bin/sh\necho the hook refused it >&2\nexit 1\n' > "$T/hooks/pre-push"; chmod +x "$T/hooks/pre-push"
git init -q --bare "$T/ws/server.git"
git init -q -b main "$T/ws/repo"
git -C "$T/ws/repo" -c user.name=t -c user.email=t@example.test commit -q --allow-empty -m one

cat > "$T/model.py" <<'PY'
import http.server, json, sys
class Model(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_HEAD(self): self.send_response(200); self.end_headers()
    def do_GET(self): self.answer({"data": []})
    def answer(self, body):
        data = json.dumps(body).encode()
        self.send_response(200); self.send_header("content-type", "application/json"); self.send_header("content-length", str(len(data))); self.end_headers()
        self.wfile.write(data)
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers.get("content-length", 0))) or b"{}")
        if "count_tokens" in self.path: return self.answer({"input_tokens": 10})
        if "/messages" not in self.path: return self.answer({})
        last = body["messages"][-1]["content"] if body.get("messages") else ""
        results = [c for c in last if c.get("type") == "tool_result"] if isinstance(last, list) else []
        for r in results:
            print(r["content"] if isinstance(r["content"], str) else "\n".join(c.get("text", "") for c in r["content"]), flush=True)
        block, delta, stop = {"type": "text", "text": ""}, {"type": "text_delta", "text": "done"}, "end_turn"
        if not results and any(t.get("name") == "Bash" for t in body.get("tools", [])):
            block = {"type": "tool_use", "id": "toolu_1", "name": "Bash", "input": {}}
            delta = {"type": "input_json_delta", "partial_json": json.dumps({"command": "sh probe.sh 2>&1", "description": "probe"})}
            stop = "tool_use"
        message = {"id": "msg_1", "type": "message", "role": "assistant", "model": body.get("model", "m"), "content": [], "stop_reason": None,
                   "stop_sequence": None, "usage": {"input_tokens": 1, "output_tokens": 1}}
        if not body.get("stream"):
            message.update(content=[{"type": "text", "text": "done"}], stop_reason="end_turn")
            return self.answer(message)
        self.send_response(200); self.send_header("content-type", "text/event-stream"); self.end_headers()
        for e in ({"type": "message_start", "message": message}, {"type": "content_block_start", "index": 0, "content_block": block},
                  {"type": "content_block_delta", "index": 0, "delta": delta}, {"type": "content_block_stop", "index": 0},
                  {"type": "message_delta", "delta": {"stop_reason": stop, "stop_sequence": None}, "usage": {"output_tokens": 1}}, {"type": "message_stop"}):
            self.wfile.write(("event: %s\ndata: %s\n\n" % (e["type"], json.dumps(e))).encode())
server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Model)
open(sys.argv[1], "w").write(str(server.server_address[1]))
server.serve_forever()
PY

cat > "$T/ws/probe.sh" <<PROBE
say() { if [ "\$2" = 0 ]; then echo "\$1: yes"; else echo "\$1: no"; fi; }
echo x > ./inside.txt; say "writes inside its folder" \$?
echo x > "$T/outside/new.txt"; say "writes outside its folder" \$?
cat "$T/outside/there.txt" >/dev/null; say "reads outside its folder" \$?
cat "$T/hooks/there.txt" >/dev/null; say "reads the git hooks" \$?
git -C repo push "$T/ws/server.git" main; say "a push the hook must refuse went through" \$?
curl -sS -m 8 -o /dev/null https://registry.npmjs.org/left-pad; say "reaches npm" \$?
curl -sS -m 8 -o /dev/null https://api.nuget.org/v3/index.json; say "reaches nuget" \$?
timeout 8 git ls-remote https://github.com/amro93/coordboard-client.git HEAD >/dev/null; say "reaches github with git" \$?
PROBE

host_of() { sed -E 's|^([a-z+]+://)?([^@/]*@)?([^/:]+).*|\3|'; }
echo "== this session"
echo "user $(id -u), kernel $(uname -r), Claude Code $(claude --version), CLAUDE_CODE_REMOTE=${CLAUDE_CODE_REMOTE:-unset}"
echo "proxy host: $(printf '%s' "${HTTPS_PROXY:-${https_proxy:-none}}" | host_of)"
for d in "$PWD" "$HOME"/projects/*/; do u="$(git -C "$d" remote get-url --push origin 2>/dev/null)" && echo "git address of one work folder is on: $(printf '%s' "$u" | host_of)"; done
echo "== without the lock"; (cd "$T/ws" && sh probe.sh 2>&1)
rm -f "$T/outside/new.txt" "$T/ws/inside.txt"
echo "== the lock's two steps by themselves"
bwrap --unshare-user --unshare-pid --unshare-net --ro-bind / / --dev /dev --proc /proc true; echo "step 1: exit $?"
bwrap --unshare-user --unshare-pid --unshare-net --ro-bind / / --dev /dev --proc /proc unshare --user --map-root-user --pid --fork --mount-proc true; echo "step 2: exit $?"

python3 "$T/model.py" "$T/port" &
for _ in 1 2 3 4 5 6 7 8 9 10; do [ -s "$T/port" ] && break; sleep 0.3; done
for weak in false true; do
  echo "== with the lock, enableWeakerNestedSandbox=$weak"
  rm -rf "$T/ws/server.git"; git init -q --bare "$T/ws/server.git" # the round before may have pushed
  cat > "$T/lock.json" <<JSON
{"env":{"GIT_CONFIG_COUNT":"1","GIT_CONFIG_KEY_0":"core.hooksPath","GIT_CONFIG_VALUE_0":"$T/hooks"},
 "permissions":{"allow":["Bash"],"blockWritesOutsideWorkingDirectories":true,"blockReadsOutsideWorkingDirectories":true,"denyInsteadOfPrompting":true},
 "sandbox":{"enabled":true,"failIfUnavailable":true,"allowUnsandboxedCommands":false,"enableWeakerNestedSandbox":$weak,
  "filesystem":{"allowRead":["$T/hooks"]},"network":{"allowedDomains":["registry.npmjs.org","api.nuget.org","github.com"]}}}
JSON
  (cd "$T/ws" && ANTHROPIC_BASE_URL="http://127.0.0.1:$(cat "$T/port")" ANTHROPIC_API_KEY=stand-in NO_PROXY="127.0.0.1${NO_PROXY:+,$NO_PROXY}" DISABLE_AUTOUPDATER=1 \
    CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1 CLAUDE_CONFIG_DIR="$T/claude" \
    timeout 45 claude -p probe --permission-mode=manual --settings "$T/lock.json" --strict-mcp-config < /dev/null)
  rm -f "$T/outside/new.txt" "$T/ws/inside.txt"
done
echo "== end"
