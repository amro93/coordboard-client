"""A board that answers sign-in and enrolment like the real one, behind an httpx transport."""

from __future__ import annotations

import base64
import json
from typing import Any
from urllib.parse import parse_qsl
from uuid import UUID, uuid4

import httpx
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.serialization import load_der_public_key

from coordboard_client import device_keys

SERVER = "https://board.test"
REFRESH = "refresh-secret"
DEVICE_CODE = "device-code-secret"


def jwt(**claims: Any) -> str:
    def part(value: Any) -> str:
        return base64.urlsafe_b64encode(json.dumps(value).encode()).rstrip(b"=").decode()

    return f"{part({'alg': 'none'})}.{part(claims)}.sig"


class Clock:
    def __init__(self) -> None:
        self.now = 1_800_000_000.0
        self.waits: list[float] = []

    def __call__(self) -> float:
        return self.now

    async def sleep(self, seconds: float) -> None:
        self.waits.append(seconds)
        self.now += seconds


class FakeBoard:
    def __init__(self) -> None:
        self.clock = Clock()
        self.requests: list[httpx.Request] = []
        self.device_flow = True
        self.answers: list[str | int | Exception] = []
        """What the next token polls answer before the approval: an OAuth error, a status, or a broken connection."""
        self.claims: dict[str, Any] = {"project": "CB", "agent": "coord-client-1"}
        self.enrol_status = "approved"
        self.devices: dict[UUID, tuple[str, str]] = {}  # id: (status, public key)
        self.homes: list[dict[str, Any]] = []
        self.refresh_tokens = {REFRESH}
        self.transport = httpx.MockTransport(self._answer)

    def forms(self, path: str) -> list[dict[str, str]]:
        return [dict(parse_qsl(r.content.decode())) for r in self.requests if r.url.path == path]

    def paths(self) -> list[str]:
        return [f"{r.method} {r.url.path}" for r in self.requests]

    def _answer(self, request: httpx.Request) -> httpx.Response:
        self.requests.append(request)
        path = request.url.path
        if path == "/.well-known/openid-configuration":
            found = {"token_endpoint": f"{SERVER}/connect/token"}
            if self.device_flow:
                found["device_authorization_endpoint"] = f"{SERVER}/connect/device"
            return httpx.Response(200, json=found)
        if path == "/connect/device":
            verify = f"{SERVER}/connect/verify"
            codes = {"device_code": DEVICE_CODE, "user_code": "1234-5678", "expires_in": 600, "interval": 5}
            uris = {"verification_uri": verify, "verification_uri_complete": f"{verify}?user_code=1234-5678"}
            return httpx.Response(200, json=codes | uris)
        if path == "/connect/token":
            return self._token(dict(parse_qsl(request.content.decode())))
        if path == "/api/v1/coord/devices/token":
            return self._device_token(json.loads(request.content))
        bearer = request.headers.get("authorization", "")
        if not bearer.startswith("Bearer "):
            return httpx.Response(401, json={"title": "Unauthorized"})
        return self._api(request, bearer.removeprefix("Bearer "))

    def _token(self, form: dict[str, str]) -> httpx.Response:
        if form["grant_type"] == "refresh_token":
            if form["refresh_token"] not in self.refresh_tokens:
                return httpx.Response(400, json={"error": "invalid_grant"})
        elif self.answers:
            answer = self.answers.pop(0)
            if isinstance(answer, Exception):
                raise answer
            if isinstance(answer, int):
                return httpx.Response(answer, text="<html>deploying</html>")
            return httpx.Response(400, json={"error": answer, "error_description": f"about {answer}"})
        token = {"access_token": jwt(kind="person", **self.claims), "expires_in": 300, "refresh_token": REFRESH}
        return httpx.Response(200, json=token)

    def _device_token(self, body: dict[str, str]) -> httpx.Response:
        device_id = UUID(body["deviceId"])
        status, public_key = self.devices.get(device_id, ("", ""))
        if status != "approved":
            return httpx.Response(401, json={"title": "Unauthorized", "detail": "device not approved"})
        key = load_der_public_key(base64.b64decode(public_key))
        assert isinstance(key, ec.EllipticCurvePublicKey)
        claims = device_keys.verify_es256(body["assertion"], key)
        assert claims is not None
        assert claims["sub"] == str(device_id)
        assert claims["aud"] == f"{SERVER}/api/v1/coord/devices/token"
        return httpx.Response(200, json={"accessToken": jwt(kind="device", id=str(device_id)), "expiresIn": 900})

    def _api(self, request: httpx.Request, bearer: str) -> httpx.Response:
        parts = request.url.path.removeprefix("/api/v1/coord/").split("/")
        person = (device_keys.read_payload(bearer) or {}).get("kind") == "person"
        match parts:
            case ["projects", _, "devices", "enroll"]:
                assert person, "a device is enrolled by a person"
                body = json.loads(request.content)
                if any(k == body["publicKey"] and s in ("pending", "approved") for s, k in self.devices.values()):
                    return httpx.Response(400, json={"title": "Bad", "detail": "this key is already enrolled"})
                device_id = uuid4()
                self.devices[device_id] = (self.enrol_status, body["publicKey"])
                found = {"deviceId": str(device_id), "status": self.enrol_status, "fingerprint": "f" * 64}
                return httpx.Response(200, json=found)
            case ["projects", _, "devices", device_id]:
                return httpx.Response(200, json={"status": self.devices[UUID(device_id)][0], "name": "PC"})
            case ["devices", device_id, "rotate"]:
                body = json.loads(request.content)
                key = load_der_public_key(base64.b64decode(body["newPublicKey"]))
                assert isinstance(key, ec.EllipticCurvePublicKey)
                claims = device_keys.verify_es256(body["proof"], key)
                assert claims is not None
                assert claims["deviceId"] == device_id
                self.devices[UUID(device_id)] = ("approved", body["newPublicKey"])
                return httpx.Response(200, json={"fingerprint": "e" * 64})
            case ["projects", _, "tools", "agent_save"]:
                assert person
                self.homes.append(json.loads(request.content))
                return httpx.Response(200, json={"text": "saved"})
        return httpx.Response(404, json={"title": "Not found"})
