"""Trial of an update from one version to the next with a working agent: python wake.py <old exe> <new zip> <rid>. Never merged.
Old version: sign in, a wake, a stop. Update with the client's own command. New version: a wake, stops. Then the old version again.
The board and the agent are stand-ins; no real key or account."""
import base64, hashlib, http.server, json, os, pathlib, queue, re, shutil, signal, subprocess, sys, tempfile, threading, time, uuid, zipfile

old_exe, new_zip, rid = os.path.abspath(sys.argv[1]), os.path.abspath(sys.argv[2]), sys.argv[3]
WIN = os.name == "nt"
T = pathlib.Path(tempfile.mkdtemp()).resolve()
PORT = 5099
BASE = f"http://127.0.0.1:{PORT}"
TOKEN = "e30." + base64.urlsafe_b64encode(json.dumps({"project": "TST"}).encode()).decode().rstrip("=") + ".none"
WHO = "66666666-7777-8888-9999-000000000000"
work = T / "work"; work.mkdir(); subprocess.run(["git", "init", "-q", str(work)], check=True)
agent_log = T / "agent.log"; agent_log.touch(); sleep_file = T / "sleep"
stub = T / "stub.py"
stub.write_text(f'''import json, os, sys, time
p = sys.stdin.read()
open({str(agent_log)!r}, "a", encoding="utf-8").write(json.dumps({{"cwd": os.getcwd(), "args": sys.argv[1:], "prompt": p}}) + "\\n")
def say(x): print(json.dumps(x), flush=True)
say({{"type": "thread.started", "thread_id": "thread-trial"}})
if os.path.exists({str(sleep_file)!r}): time.sleep(300)
say({{"type": "item.completed", "item": {{"type": "agent_message", "text": "done"}}}})
say({{"type": "turn.completed", "usage": {{"input_tokens": 10, "output_tokens": 5}}}})
''', encoding="utf-8")
offered = T / "new.zip"; shutil.copy(new_zip, offered)
sha = hashlib.sha256(offered.read_bytes()).hexdigest()

failed = []
def say(x): print(time.strftime("%H:%M:%S", time.gmtime()), x, flush=True)
def check(ok, what):
    say(("ok    " if ok else "FAIL  ") + what)
    if not ok: failed.append(what)
    return ok
def wait(f, s):
    end = time.time() + s
    while time.time() < end:
        r = f()
        if r: return r
        time.sleep(0.3)
    return None

calls, runs, versions = [], [], []
pending, seq = [], [100]
streams, silent = [], threading.Event()
offer = threading.Event()

class Board(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    def log_message(self, *a): pass
    def answer(self, body, code=200):
        d = json.dumps(body).encode()
        self.send_response(code); self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(d))); self.end_headers(); self.wfile.write(d)
    def body(self):
        if "chunked" not in (self.headers.get("Transfer-Encoding") or "").lower(): return self.rfile.read(int(self.headers.get("Content-Length") or 0))
        d = b""
        while n := int(self.rfile.readline().split(b";")[0], 16): d += self.rfile.read(n); self.rfile.readline()
        self.rfile.readline(); return d
    def hush(self):
        t = time.time()
        while silent.is_set() and time.time() - t < 200: time.sleep(0.2)
    def do_GET(self):
        p = self.path.split("?")[0]; calls.append("GET " + p); self.hush()
        if p.endswith("/openid-configuration"): return self.answer({"authorization_endpoint": BASE + "/connect/authorize", "token_endpoint": BASE + "/connect/token", "device_authorization_endpoint": BASE + "/connect/device"})
        if p.endswith("/client/latest"):
            return self.answer({"version": NEW, "os": rid, "file": "new.zip", "size": offered.stat().st_size, "sha256": sha})
        if "/client/builds/" in p:
            d = offered.read_bytes(); self.send_response(200); self.send_header("Content-Type", "application/zip"); self.send_header("Content-Length", str(len(d))); self.end_headers(); self.wfile.write(d); return
        if p.endswith("/push"):
            q = queue.Queue(); self.send_response(200); self.send_header("Content-Type", "text/event-stream"); self.send_header("Connection", "close"); self.end_headers(); self.close_connection = True
            self.wfile.write(f'event: ready\ndata: {{"head":{seq[0]}}}\n\n'.encode()); self.wfile.flush(); streams.append(q)
            try:
                while True:
                    try: e = q.get(timeout=0.5)
                    except queue.Empty: e = ": beat\n\n"
                    self.wfile.write(e.encode()); self.wfile.flush()
            except OSError: pass
            finally: streams.remove(q)
            return
        if re.search(r"/devices/[0-9a-f-]+$", p): return self.answer({"status": "approved", "name": "runner", "fingerprint": "test", "lastSeenAt": None})
        if p.endswith("/agents"):
            return self.answer([{"participantId": WHO, "handle": "trial-agent", "name": "Trial agent", "app": "codex", "model": None, "roles": [], "paused": False, "retired": False, "limitUntil": None}])
        if p.endswith("/events"): time.sleep(5); return self.answer({"head": seq[0], "events": []})
        if p.endswith(("/projects", "/actions", "/receipts", "/trunk-candidates")): return self.answer([])
        return self.answer({"title": "not here"}, 404)
    def do_POST(self):
        p = self.path.split("?")[0]; raw = self.body().decode("utf-8", "replace"); calls.append("POST " + p); self.hush()
        if p.endswith("/report"):
            for v in re.findall(r'"clientVersion":"([^"]+)"', raw): versions.append(v.replace("\\u002B", "+"))
        if p.endswith("/runs"): runs.append(json.loads(raw))
        if p == "/connect/device": return self.answer({"device_code": "d", "user_code": "TEST", "verification_uri": BASE + "/device", "expires_in": 600, "interval": 1})
        if p == "/connect/token": return self.answer({"access_token": TOKEN, "expires_in": 3600, "refresh_token": "test"})
        if p.endswith("/devices/enroll"): return self.answer({"deviceId": "11111111-2222-3333-4444-555555555555", "status": "approved", "fingerprint": "test"})
        if p.endswith("/token"): return self.answer({"accessToken": TOKEN, "expiresIn": 3600})
        if p.endswith("/claim"):
            m, pending[:] = list(pending), []
            return self.answer({"messages": m, "notices": None, "unreadFingerprint": ",".join(str(x["number"]) for x in m) or None, "currentCard": None, "paused": False})
        if p.endswith(("/register", "/heartbeat")): return self.answer({"instance": json.loads(raw or "{}").get("instance"), "draining": False, "lastSeenAt": None})
        return self.answer({})
    def do_PUT(self): self.body(); self.hush(); self.answer({})
    def do_DELETE(self): calls.append("DELETE " + self.path.split("?")[0]); self.hush(); self.answer({})

exe_name = "coordboard-client.exe" if WIN else "coordboard-client"
unpacked = T / "look"
with zipfile.ZipFile(offered) as z: z.extractall(unpacked)
if not WIN: os.chmod(unpacked / exe_name, 0o755)
version = lambda e: subprocess.run([str(e), "--version"], capture_output=True, text=True).stdout.strip()
OLD, NEW = version(old_exe), version(unpacked / exe_name)
server = http.server.ThreadingHTTPServer(("127.0.0.1", PORT), Board); server.daemon_threads = True; server.handle_error = lambda *a: None  # a client that hung up
threading.Thread(target=server.serve_forever, daemon=True).start()
say(f"{OLD} -> {NEW} on {sys.platform}")

out = T / "client.out"
def start(*args):
    f = open(out, "ab"); f.write(b"\n--- start\n"); f.flush()
    kw = {"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP} if WIN else {"start_new_session": True}
    q = subprocess.Popen([old_exe, *args], stdout=f, stderr=f, stdin=subprocess.DEVNULL, **kw)
    threading.Thread(target=q.wait, daemon=True).start()  # as a shell does: else an ended client stays a zombie and the updater waits for it
    return q
def owner(port):
    if WIN:
        r = subprocess.run(["powershell", "-NoProfile", "-Command", f"(Get-NetTCPConnection -LocalPort {port} -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1).OwningProcess"], capture_output=True, text=True).stdout.strip()
    else: r = subprocess.run(["lsof", "-nP", "-t", f"-iTCP:{port}", "-sTCP:LISTEN"], capture_output=True, text=True).stdout.split("\n")[0]
    return int(r) if r else None
def program(pid):
    if WIN: return subprocess.run(["powershell", "-NoProfile", "-Command", f"(Get-Process -Id {pid}).Path"], capture_output=True, text=True).stdout.strip()
    return subprocess.run(["ps", "-o", "command=", "-p", str(pid)], capture_output=True, text=True).stdout.strip()
def kill(pid): subprocess.run(["taskkill", "/F", "/PID", str(pid)] if WIN else ["kill", "-9", str(pid)], capture_output=True)
number = [0]
def wake(which):
    number[0] += 1; n = number[0]; before = len(runs); lines = len(agent_log.read_text(encoding="utf-8").splitlines())
    pending.append({"number": n, "id": str(uuid.uuid4()), "priority": "normal", "from": "tester", "title": f"Trial message {n}", "body": f"Please read trial message {n}.", "card": None, "stillOpen": True, "kind": "request"})
    seq[0] += 1
    for q in list(streams): q.put(f'id: {seq[0]}\nevent: message\ndata: {json.dumps({"participantId": WHO, "kind": "request"})}\n\n')
    t = time.time()
    got = wait(lambda: (lambda l: json.loads(l[-1]) if len(l) > lines else None)(agent_log.read_text(encoding="utf-8").splitlines()), 60)
    check(bool(got) and f"trial message {n}" in got["prompt"].lower(), f"{which}: the wake reached the agent" + (f" after {time.time() - t:.1f} s" if got else ""))
    if got: check(os.path.realpath(got["cwd"]) == os.path.realpath(work), f"{which}: in its folder")
    return before, n
def ends(which, before, n):
    ok = wait(lambda: len(runs) > before, 60)
    r = runs[-1] if ok else {}
    check(bool(ok) and r.get("result") == "ok" and n in r.get("messageNumbers", []), f"{which}: the run ended and the board has it ({r.get('result')}, {r.get('error')})")
def live(which, v):
    k = len(versions)
    check(bool(wait(lambda: v in versions[k:], 90)), f"{which}: it reports {v}")
    time.sleep(2)  # the stream of the client before it is noticed as gone by then
    check(bool(wait(lambda: streams, 60)), f"{which}: it listens to the board")
    signins = sum(c in ("POST /connect/device",) for c in calls); enrols = sum(c.endswith("/devices/enroll") for c in calls)
    check(signins == 1 and enrols == 1, f"{which}: the sign-in from the start holds (codes asked: {signins}, enrolled: {enrols})")
def stop(which, p, port, limit):
    t = time.time()
    if WIN: os.kill(p.pid, signal.CTRL_BREAK_EVENT)
    else: os.killpg(p.pid, signal.SIGINT)
    ended = wait(lambda: p.poll() is not None and owner(port) is None, 150); s = time.time() - t
    if limit: check(bool(ended) and s <= limit, f"{which}: stopped after {s:.1f} s")
    else: say(f"note  {which}: stopped after {s:.1f} s" if ended else f"note  {which}: not stopped after {s:.0f} s")
    if not ended:
        while o := owner(port): kill(o); time.sleep(1)
def slow_stop(which, p, port, limit):
    """In the middle of a run, and the board does not answer any more."""
    sleep_file.touch(); before, n = wake(which + ", long run"); time.sleep(2); silent.set()
    stop(which + ", in a run, silent board", p, port, limit)
    silent.clear(); sleep_file.unlink(); pending.clear(); return before

try:
    p = start("connect", "--server", BASE, "--project", "TST", "--code")
    text = lambda: out.read_text(encoding="utf-8", errors="replace")
    if not check(bool(wait(lambda: "Signed in to project TST" in text(), 90)), "the old client signed in"): raise SystemExit
    port = int(re.search(r"listening on http://127\.0\.0\.1:(\d+)", text()).group(1)); time.sleep(2)
    kill(owner(port)); wait(lambda: owner(port) is None, 30)
    home = pathlib.Path.home()
    settings = next(d for d in ([pathlib.Path(os.environ["APPDATA"]) / "coordboard"] if WIN else [home / "Library/Application Support/coordboard", home / ".config/coordboard"]) if (d / "client.json").exists())
    cfg = json.loads((settings / "client.json").read_text(encoding="utf-8-sig"))
    cfg["agents"] = {"trial-agent": {"workDir": str(work), "app": "codex"}}
    cfg["adapters"] = {"codex": {"command": sys.executable, "freshArgs": [str(stub), "fresh"], "resumeArgs": [str(stub), "{cliSessionId}"], "promptVia": "stdin", "parser": "codex-json"}}
    (settings / "client.json").write_text(json.dumps(cfg, indent=2), encoding="utf-8")

    p = start("serve"); wait(lambda: owner(port), 60); live("1 old", OLD); ends("1 old", *wake("1 old"))
    slow_stop("1 old", p, port, 0)
    p = start("serve"); wait(lambda: owner(port), 60); live("2 old again", OLD); was = owner(port)
    u = subprocess.run([old_exe, "update"], capture_output=True, text=True, timeout=600); say(f"update: exit {u.returncode}: {(u.stdout + u.stderr).strip()[-300:]}")
    now = wait(lambda: (lambda o: o if o and o != was else None)(owner(port)), 150)
    check(bool(now), "a client runs again without help"); say(f"now running: {program(now) if now else None}")
    live("3 new", NEW); ends("3 new", *wake("3 new"))
    read = lambda: json.loads((settings / "client-build.json").read_text(encoding="utf-8-sig"))
    t = time.time(); wait(lambda: read().get("lastUpdate"), 180); pointer = read(); say(f"pointer (after {time.time() - t:.1f} s more): " + json.dumps(pointer)); time.sleep(5)
    check((pointer.get("lastUpdate") or {}).get("outcome") == "updated", "recorded as updated")
    after = json.loads((settings / "client.json").read_text(encoding="utf-8-sig"))
    check((after.get("agents") or {}).get("trial-agent", {}).get("workDir") == str(work), "the settings keep the agent and its folder")
    kill(owner(port)); wait(lambda: owner(port) is None, 30)

    p = start("serve"); wait(lambda: owner(port), 60); live("4 new, started by hand", NEW); ends("4 new", *wake("4 new"))
    stop("4 new, nothing to do", p, port, 15)
    p = start("serve"); wait(lambda: owner(port), 60); live("5 new", NEW); before = slow_stop("5 new", p, port, 20)
    p = start("serve"); wait(lambda: owner(port), 60); live("6 new, after that stop", NEW)
    say(f"note  runs the board got for the cut one: {[(r.get('result'), r.get('messageNumbers')) for r in runs[before:]]}")
    ends("6 new", *wake("6 new")); stop("6 new, nothing to do", p, port, 15)

    pointer = json.loads((settings / "client-build.json").read_text(encoding="utf-8-sig"))
    pointer["active"], pointer["previous"] = pointer["previous"], pointer["active"]
    (settings / "client-build.json").write_text(json.dumps(pointer, indent=2), encoding="utf-8")
    p = start("serve"); wait(lambda: owner(port), 60); live("7 way back", OLD); ends("7 way back", *wake("7 way back")); say(f"now running: {program(owner(port))}")
    stop("7 way back, nothing to do", p, port, 0)
except SystemExit: pass
except Exception as e:
    import traceback; traceback.print_exc(); failed.append(repr(e))
finally:
    print("--- client"); print("\n".join(l for l in out.read_text(encoding="utf-8", errors="replace").splitlines() if "local UI" not in l)[-6000:])
    print("--- runs"); [print({k: r.get(k) for k in ("result", "exitCode", "messageNumbers", "error")}) for r in runs]
    print("--- agent"); [print(l[:200]) for l in agent_log.read_text(encoding="utf-8").splitlines()]
    o = [owner(port)] if "port" in globals() else []
    [kill(x) for x in o if x]
print("PASSED" if not failed else f"FAILED: {failed}", flush=True); os._exit(1 if failed else 0)
