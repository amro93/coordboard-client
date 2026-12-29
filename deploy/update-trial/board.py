"""A stand-in for the board: device sign-in for a made-up project, one agent, one client build, nothing else. No real key or account."""
import base64, http.server, json, os, re, sys, time

port, folder, log_path = int(sys.argv[1]), sys.argv[2], sys.argv[3]
manifest = json.load(open(os.path.join(folder, "latest.json"), encoding="utf-8"))
build = manifest["builds"][0]
base = f"http://127.0.0.1:{port}"
token = "e30." + base64.urlsafe_b64encode(json.dumps({"project": "TST"}).encode()).decode().rstrip("=") + ".none"
device = "11111111-2222-3333-4444-555555555555"
agent = {"participantId": "66666666-7777-8888-9999-000000000000", "handle": "trial-agent", "name": "Trial agent", "app": "codex", "model": None,
         "roles": [], "paused": False, "retired": False, "limitUntil": None}


class Board(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def note(self, line):
        with open(log_path, "a", encoding="utf-8") as f:
            f.write(line + "\n")

    def answer(self, body, code=200):
        data = json.dumps(body).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        path = self.path.split("?")[0]
        self.note("GET " + path)
        if path.endswith("/.well-known/openid-configuration"):
            return self.answer({"authorization_endpoint": base + "/connect/authorize", "token_endpoint": base + "/connect/token",
                                "device_authorization_endpoint": base + "/connect/device"})
        if path.endswith("/client/latest"):
            return self.answer({"version": manifest["version"], **build})
        if "/client/builds/" in path:
            file = os.path.join(folder, build["file"])
            self.send_response(200)
            self.send_header("Content-Type", "application/zip")
            self.send_header("Content-Length", str(os.path.getsize(file)))
            self.end_headers()
            with open(file, "rb") as f:
                while chunk := f.read(1 << 20):
                    self.wfile.write(chunk)
            return None
        if re.search(r"/devices/[0-9a-f-]+$", path):
            return self.answer({"status": "approved", "name": "runner", "fingerprint": "test", "lastSeenAt": None})
        if path.endswith("/events"):
            time.sleep(5)
            return self.answer({"head": 0, "events": []})
        if path.endswith("/agents"):
            return self.answer([agent])
        if path.endswith("/projects") or path.endswith("/actions"):
            return self.answer([])
        return self.answer({"title": "not here"}, 404)

    def body(self):
        if "chunked" not in (self.headers.get("Transfer-Encoding") or "").lower():
            return self.rfile.read(int(self.headers.get("Content-Length") or 0))
        data = b""
        while size := int(self.rfile.readline().split(b";")[0], 16):
            data += self.rfile.read(size)
            self.rfile.readline()
        self.rfile.readline()
        return data

    def do_POST(self):
        path = self.path.split("?")[0]
        raw = self.body().decode("utf-8", "replace")
        self.note("POST " + path + ((" " + raw[:3000]) if path.endswith(("/report", "/actions")) else ""))
        if path == "/connect/device":
            return self.answer({"device_code": "d", "user_code": "TEST", "verification_uri": base + "/device", "expires_in": 600, "interval": 1})
        if path == "/connect/token":
            return self.answer({"access_token": token, "expires_in": 3600, "refresh_token": "test"})
        if path.endswith("/devices/enroll"):
            return self.answer({"deviceId": device, "status": "approved", "fingerprint": "test"})
        if path.endswith("/devices/token"):
            return self.answer({"accessToken": token, "expiresIn": 3600})
        if path.endswith("/register") or path.endswith("/heartbeat"):
            return self.answer({"instance": json.loads(raw or "{}").get("instance"), "draining": False, "lastSeenAt": None})
        return self.answer({})

    def do_DELETE(self):
        self.note("DELETE " + self.path.split("?")[0])
        self.answer({})


http.server.ThreadingHTTPServer(("127.0.0.1", port), Board).serve_forever()
