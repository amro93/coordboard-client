"""The board's HTTP API, as far as sign-in and enrolment need it (the .NET client's ``Server/HttpServerApi.cs``)."""

from __future__ import annotations

import asyncio
import random
from collections.abc import Awaitable, Callable, Mapping
from dataclasses import dataclass
from typing import Any, Self
from urllib.parse import quote, urljoin, urlsplit
from uuid import UUID

import httpx

from coordboard_client.config import ConfigStore

BROWSER_ONLY_MESSAGE = (
    "Do this in the board in your browser, signed in: the coordboard client's sign-in can't "
    "(it only lists projects, connects this computer and sets up agents)."
)
MAX_RETRIES = 5
RETRY_BASE = 0.5


class BoardError(Exception):
    """The board refused a call, or its answer can't be used. ``code`` is the answer's OAuth ``error``, if any."""

    def __init__(self, status: int, message: str, code: str | None = None) -> None:
        super().__init__(message)
        self.status = status
        self.code = code


@dataclass(frozen=True)
class IssuedToken:
    access_token: str
    expires_in: int

    def __repr__(self) -> str:
        return f"IssuedToken(expires_in={self.expires_in})"


@dataclass(frozen=True)
class SignInTokens(IssuedToken):
    refresh_token: str | None = None

    __repr__ = IssuedToken.__repr__


@dataclass(frozen=True)
class Discovery:
    token_endpoint: str
    device_authorization_endpoint: str | None


@dataclass(frozen=True)
class DeviceAuthorization:
    device_code: str
    user_code: str
    verification_uri: str
    verification_uri_complete: str | None
    expires_in: int
    interval: int


@dataclass(frozen=True)
class EnrolledDevice:
    device_id: UUID
    status: str
    fingerprint: str


class Answer:
    """A JSON object from the board, read field by field with a plain error for a missing one."""

    def __init__(self, call: str, response: httpx.Response) -> None:
        self._call = call
        self._status = response.status_code
        try:
            data = response.json()
        except ValueError:
            data = None
        if not isinstance(data, dict):
            raise BoardError(self._status, f"{call}: the answer is not a JSON object (is this the board's address?)")
        self.data: dict[str, Any] = data

    def text(self, name: str) -> str:
        value = self.optional_text(name)
        if not value:
            raise BoardError(self._status, f"{self._call}: the answer has no {name}")
        return value

    def optional_text(self, name: str) -> str | None:
        value = self.data.get(name)
        return value if isinstance(value, str) else None

    def number(self, name: str, default: int) -> int:
        value = self.data.get(name)
        return value if isinstance(value, int) and not isinstance(value, bool) else default

    def guid(self, name: str) -> UUID:
        try:
            return UUID(self.text(name))
        except ValueError:
            raise BoardError(self._status, f"{self._call}: the answer has no valid {name}") from None


class BoardApi:
    """Calls the server of ``config``. Use as an async context manager."""

    def __init__(
        self,
        config: ConfigStore,
        transport: httpx.AsyncBaseTransport | None = None,
        sleep: Callable[[float], Awaitable[None]] = asyncio.sleep,
    ) -> None:
        self._config = config
        self._sleep = sleep
        self._http = httpx.AsyncClient(
            transport=transport, timeout=httpx.Timeout(60, connect=15), follow_redirects=True
        )

    async def __aenter__(self) -> Self:
        return self

    async def __aexit__(self, *_: object) -> None:
        await self._http.aclose()

    async def discover(self) -> Discovery:
        answer = await self._call("GET", "/.well-known/openid-configuration")
        return Discovery(answer.text("token_endpoint"), answer.optional_text("device_authorization_endpoint"))

    async def request_device_authorization(self, endpoint: str, form: Mapping[str, str]) -> DeviceAuthorization:
        answer = await self._call("POST", endpoint, form=form)
        return DeviceAuthorization(
            answer.text("device_code"),
            answer.text("user_code"),
            answer.text("verification_uri"),
            answer.optional_text("verification_uri_complete"),
            answer.number("expires_in", 600),
            answer.number("interval", 5),
        )

    async def request_token(self, endpoint: str, form: Mapping[str, str]) -> SignInTokens:
        answer = await self._call("POST", endpoint, form=form)
        return SignInTokens(
            answer.text("access_token"), answer.number("expires_in", 300), answer.optional_text("refresh_token")
        )

    async def enroll_device(self, user_token: str, project: str, name: str, public_key: str) -> EnrolledDevice:
        path = f"{_project(project)}/devices/enroll"
        answer = await self._call("POST", path, user_token, {"name": name, "publicKey": public_key})
        return EnrolledDevice(answer.guid("deviceId"), answer.text("status"), answer.text("fingerprint"))

    async def device_status(self, bearer: str, project: str, device_id: UUID) -> str:
        answer = await self._call("GET", f"{_project(project)}/devices/{device_id}", bearer)
        return answer.text("status")

    async def device_token(self, device_id: UUID, assertion: str) -> IssuedToken:
        body = {"deviceId": str(device_id), "assertion": assertion}
        answer = await self._call("POST", "/api/v1/coord/devices/token", body=body)
        return IssuedToken(answer.text("accessToken"), answer.number("expiresIn", 0))

    async def rotate_key(self, device_token: str, device_id: UUID, new_public_key: str, proof: str) -> str:
        body = {"newPublicKey": new_public_key, "proof": proof}
        answer = await self._call("POST", f"/api/v1/coord/devices/{device_id}/rotate", device_token, body)
        return answer.text("fingerprint")

    async def call_tool(self, bearer: str, project: str, tool: str, arguments: Mapping[str, Any]) -> str:
        answer = await self._call("POST", f"{_project(project)}/tools/{quote(tool, safe='')}", bearer, arguments)
        return answer.optional_text("text") or ""

    async def _call(
        self,
        method: str,
        url: str,
        bearer: str | None = None,
        body: Mapping[str, Any] | None = None,
        form: Mapping[str, str] | None = None,
    ) -> Answer:
        config = self._config.current
        if config.server_url is None:
            raise BoardError(0, "No server is configured.")
        headers = {} if bearer is None else {"Authorization": f"Bearer {bearer}"}
        if (config.tenant or "").strip():
            headers["tenant"] = config.tenant or ""
        address = urljoin(config.server_url + "/", url)
        attempt = 0
        while True:
            try:
                response = await self._http.request(method, address, headers=headers, json=body, data=form)
            except httpx.TransportError as e:
                # A POST is only sent again when it never reached the board.
                if attempt >= MAX_RETRIES or not (method == "GET" or isinstance(e, httpx.ConnectError)):
                    raise
            else:
                call = f"{method} {urlsplit(address).path}"
                if response.is_success:
                    return Answer(call, response)
                if attempt >= MAX_RETRIES or not _is_retryable(method, response):
                    raise _refusal(call, response)
            await self._sleep(RETRY_BASE * 2**attempt * random.uniform(0.5, 1.5))
            attempt += 1


def _project(key: str) -> str:
    return f"/api/v1/coord/projects/{quote(key, safe='')}"


def _is_retryable(method: str, response: httpx.Response) -> bool:
    status = response.status_code
    if method == "GET":
        return status in (408, 425, 429) or status >= 500
    # Another call only when the board answered without doing anything.
    return status in (429, 503) and "retry-after" in response.headers


def _refusal(call: str, response: httpx.Response) -> BoardError:
    status, code = response.status_code, None
    try:
        data = response.json()
    except ValueError:
        data = None
    detail: Any = response.reason_phrase or "error"
    if isinstance(data, dict):
        code = data["error"] if isinstance(data.get("error"), str) else None
        texts = (data.get(name) for name in ("detail", "title", "error_description", "error"))
        detail = next((t for t in texts if isinstance(t, str) and t), detail)
    if status == 403 and "the coordboard client cannot do this" in detail.lower():
        return BoardError(status, BROWSER_ONLY_MESSAGE, code)
    detail = detail if len(detail) <= 300 else detail[:300] + "…"
    return BoardError(status, f"{call} → {status}: {detail}", code)
