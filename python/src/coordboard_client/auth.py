"""The person's sign-in: OAuth device authorization (RFC 8628). The board shows a short code to approve in any browser.

The refresh token is kept in the OS credential store; access tokens only in memory.
"""

from __future__ import annotations

import asyncio
import time
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field

import httpx

from coordboard_client import device_keys, secrets
from coordboard_client.board import BoardApi, BoardError, Discovery, IssuedToken, SignInTokens
from coordboard_client.config import ConfigStore
from coordboard_client.secrets import CredentialStore

CLIENT_ID = "coordboard-client"
SCOPES = "openid profile offline_access coord.client"
DEVICE_CODE_GRANT = "urn:ietf:params:oauth:grant-type:device_code"
REFRESH_BEFORE = 60


class SignInError(Exception):
    """The sign-in can't start or continue."""


class NotSignedInError(SignInError):
    def __init__(self) -> None:
        super().__init__("Not signed in. Run coordboard-client connect to sign in.")


class DeviceSignInError(SignInError):
    """The device sign-in ended without an approval; ``code`` is the exact RFC 8628 error."""

    def __init__(self, code: str, message: str) -> None:
        super().__init__(message)
        self.code = code


def _ended(code: str) -> DeviceSignInError:
    reason = {
        "access_denied": "The sign-in was denied in the browser",
        "expired_token": "The code expired before it was approved",
    }.get(code, "The code is no longer valid")
    return DeviceSignInError(code, f"{reason} ({code}). Run connect again for a new code.")


class CachedToken:
    """An access token, fetched again one minute before it expires. Concurrent callers share one fetch."""

    def __init__(self, fetch: Callable[[], Awaitable[IssuedToken]], clock: Callable[[], float]) -> None:
        self._fetch, self._clock = fetch, clock
        self._lock = asyncio.Lock()
        self._token: str | None = None
        self._expires_at = 0.0

    async def get(self) -> str:
        async with self._lock:
            if self._token is None or self._clock() >= self._expires_at - REFRESH_BEFORE:
                self.set(await self._fetch())
            assert self._token is not None
            return self._token

    def set(self, issued: IssuedToken) -> None:
        self._token, self._expires_at = issued.access_token, self._clock() + issued.expires_in

    def invalidate(self) -> None:
        self._token = None


@dataclass(frozen=True)
class DevicePrompt:
    """What the person needs to approve this computer in a browser."""

    device_code: str = field(repr=False)
    user_code: str
    verification_uri: str
    verification_uri_complete: str | None
    expires_at: float
    interval: int


@dataclass(frozen=True)
class DeviceLink:
    """The project and the new agent the approval linked to this computer."""

    project: str | None
    agent: str | None


class SignIn:
    def __init__(
        self,
        board: BoardApi,
        config: ConfigStore,
        store: CredentialStore,
        clock: Callable[[], float] = time.time,
        sleep: Callable[[float], Awaitable[None]] = asyncio.sleep,
    ) -> None:
        self._board, self._config, self._store = board, config, store
        self._clock, self._sleep = clock, sleep
        self._access = CachedToken(self._refresh, clock)
        self._discovered: tuple[str, Discovery] | None = None

    async def begin_device(self, project: str | None, device_name: str | None) -> DevicePrompt:
        discovery = await self._discover()
        if discovery.device_authorization_endpoint is None:
            raise SignInError(
                "This board does not offer device sign-in (no device_authorization_endpoint in OIDC discovery). "
                "Update the board or sign in in the browser."
            )
        form = {"client_id": CLIENT_ID, "scope": SCOPES}
        hints = {"project": project, "tenant": self._config.current.tenant, "device_name": device_name}
        form |= {name: value.strip() for name, value in hints.items() if value and value.strip()}
        answer = await self._board.request_device_authorization(discovery.device_authorization_endpoint, form)
        return DevicePrompt(
            answer.device_code,
            answer.user_code,
            answer.verification_uri,
            answer.verification_uri_complete,
            self._clock() + max(1, answer.expires_in),
            max(1, answer.interval),
        )

    async def wait_device(self, prompt: DevicePrompt, notice: Callable[[str], None]) -> DeviceLink:
        """Asks until the person approved, at the pace the board wants; stores the refresh token."""
        discovery = await self._discover()
        form = {"grant_type": DEVICE_CODE_GRANT, "client_id": CLIENT_ID, "device_code": prompt.device_code}
        interval = prompt.interval
        while self._clock() < prompt.expires_at:
            try:
                tokens = await self._board.request_token(discovery.token_endpoint, form)
            except httpx.TransportError:
                interval += 5
                notice(f"The board can't be reached; trying again in {interval} s.")
            except BoardError as e:
                if e.code == "slow_down":
                    interval += 5
                    notice(f"The board asked to poll slower; waiting {interval} s.")
                elif e.code in ("access_denied", "expired_token", "invalid_grant", "invalid_token"):
                    raise _ended(e.code) from e
                elif e.status >= 500:
                    interval += 5
                    notice(f"The board answered {e.status}; trying again in {interval} s.")
                elif e.code != "authorization_pending":
                    raise
            else:
                await self._keep(tokens)
                self._access.set(tokens)
                claims = device_keys.read_payload(tokens.access_token) or {}
                project, agent = claims.get("project"), claims.get("agent")
                return DeviceLink(
                    project if isinstance(project, str) and project else None,
                    agent if isinstance(agent, str) and agent else None,
                )
            await self._sleep(interval)
        raise _ended("expired_token")

    async def is_signed_in(self) -> bool:
        return self._config.current.server_url is not None and await self._store.get(self._key()) is not None

    async def access_token(self) -> str:
        return await self._access.get()

    async def sign_out(self) -> None:
        self._access.invalidate()
        if self._config.current.server_url is not None:
            await self._store.delete(self._key())

    def _key(self) -> str:
        server = self._config.current.server_url
        if server is None:
            raise SignInError("Choose a server first.")
        return secrets.refresh_token_key(server, self._config.current.enrolment_key)

    async def _keep(self, tokens: SignInTokens) -> None:
        if tokens.refresh_token:
            await secrets.set_text(self._store, self._key(), tokens.refresh_token)

    async def _refresh(self) -> IssuedToken:
        refresh = await secrets.get_text(self._store, self._key())
        if refresh is None:
            raise NotSignedInError
        discovery = await self._discover()
        form = {"grant_type": "refresh_token", "client_id": CLIENT_ID, "refresh_token": refresh}
        try:
            tokens = await self._board.request_token(discovery.token_endpoint, form)
        except BoardError as e:
            if e.status not in (400, 401):
                raise  # not a refusal: the next call tries the same refresh token
            # The board ended the sign-in. Only the person's token goes; the device key stays, so the agents keep running.
            await self.sign_out()
            raise NotSignedInError from e
        await self._keep(tokens)
        return tokens

    async def _discover(self) -> Discovery:
        server = self._config.current.server_url
        if server is None:
            raise SignInError("Choose a server first.")
        if self._discovered is None or self._discovered[0] != server:
            self._discovered = (server, await self._board.discover())
        return self._discovered[1]
