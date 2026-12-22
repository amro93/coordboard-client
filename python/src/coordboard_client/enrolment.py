"""Enrolling this computer as a device of a project, its status and key rotation, and the projects of client.json."""

from __future__ import annotations

import re
import socket
import time
from collections.abc import Callable
from urllib.parse import quote, urlsplit
from uuid import UUID

import httpx

from coordboard_client import device_keys, secrets
from coordboard_client.auth import CachedToken, NotSignedInError, SignIn
from coordboard_client.board import BoardApi, BoardError, EnrolledDevice, IssuedToken
from coordboard_client.config import ClientConfig, ConfigStore, EnrolmentConfig, credential_authority, is_http_url
from coordboard_client.secrets import CredentialStore

NOT_CONFIGURED = "not configured"
SIGNED_OUT = "signed out"
NOT_ENROLLED = "not enrolled"
UNREACHABLE = "unreachable"
ERROR = "error"
"""The board refused the status check or failed: not proof of anything, tried again later."""

_PROJECT_KEY = re.compile(r"[A-Z0-9]{2,10}")
_PROJECT_KEY_RULE = "a project key is 2-10 letters or digits (for example BIM)"


class EnrolmentError(Exception):
    pass


def normalize_project_key(key: str) -> str:
    return key.strip().upper()


def project_key_problem(key: str | None) -> str | None:
    """What is wrong with a key the board would refuse, or None."""
    raw = (key or "").strip()
    if not raw:
        return f"a project key is required: {_PROJECT_KEY_RULE}"
    if _PROJECT_KEY.fullmatch(raw.upper()):
        return None
    return f'"{raw}" is not a valid project key: {_PROJECT_KEY_RULE}.'


class Device:
    """This computer as a device of the project ``config`` shows."""

    def __init__(
        self,
        board: BoardApi,
        config: ConfigStore,
        sign_in: SignIn,
        store: CredentialStore,
        clock: Callable[[], float] = time.time,
    ) -> None:
        self._board, self._config, self._sign_in, self._store = board, config, sign_in, store
        self._clock = clock
        self._token = CachedToken(self._fetch_token, clock)
        self.last_error: str | None = None

    async def enroll(self) -> EnrolledDevice:
        """Makes the key pair, or keeps the one this computer has, and enrols it with the signed-in person's token."""
        server, project = self._target()
        user_token = await self._sign_in.access_token()
        key_name = secrets.device_key(server, project)
        key = await device_keys.load(self._store, key_name)
        if key is None:
            key = device_keys.generate()
            await device_keys.save(self._store, key_name, key)
        name = (self._config.current.device_name or "").strip() or socket.gethostname()
        result = await self._board.enroll_device(user_token, project, name, device_keys.public_key_spki(key))

        def change(c: ClientConfig) -> None:
            c.device_id, c.device_name, c.fingerprint = result.device_id, name, result.fingerprint

        self._config.update(change)
        self._token.invalidate()
        self.last_error = None
        return result

    async def status(self) -> str:
        """The board's word for this device (pending, approved, revoked...) or one of the states above."""
        self.last_error = None
        config = self._config.current
        if not config.is_configured:
            return NOT_CONFIGURED
        if config.device_id is None:
            return NOT_ENROLLED if await self._sign_in.is_signed_in() else SIGNED_OUT
        server, project = self._target()
        if await self._store.get(secrets.device_key(server, project)) is None:
            await self.forget()
            return NOT_ENROLLED
        try:
            return await self._ask_status(project)
        except NotSignedInError as e:
            # Nobody is signed in to say whether it is pending or revoked.
            self.last_error = f"{e} The device token was refused: sign in and enrol this device again."
        except BoardError as e:
            self.last_error = str(e)
        except httpx.TransportError as e:
            self.last_error = str(e)
            return UNREACHABLE
        return ERROR

    async def _ask_status(self, project: str) -> str:
        device_id = self._device_id()
        for _ in range(2):  # a refused device token is fetched again once
            try:
                return await self._board.device_status(await self._token.get(), project, device_id)
            except BoardError as e:
                if e.status != 401:
                    raise
                self._token.invalidate()
        # Still refused: only the person's read says whether it is pending, rejected or revoked.
        return await self._board.device_status(await self._sign_in.access_token(), project, device_id)

    async def rotate(self) -> str:
        """A new key, proven with the new key and sent with the old key's device token; needs no new approval."""
        server, project = self._target()
        device_id, old_token = self._device_id(), await self._token.get()
        key = device_keys.generate()
        proof = device_keys.rotation_proof(key, device_id, self._clock())
        fingerprint = await self._board.rotate_key(old_token, device_id, device_keys.public_key_spki(key), proof)
        await device_keys.save(self._store, secrets.device_key(server, project), key)
        self._config.update(lambda c: setattr(c, "fingerprint", fingerprint))
        self._token.invalidate()
        return fingerprint

    async def forget(self) -> None:
        """Forgets the enrolment on this computer."""
        server, project = self._target()
        await self._store.delete(secrets.device_key(server, project))
        self._config.update(_clear_device)
        self._token.invalidate()

    def approval_url(self) -> str | None:
        """Where a project admin approves this device."""
        c = self._config.current
        if c.server_url is None or not c.project or c.device_id is None:
            return None
        origin = f"{urlsplit(c.server_url).scheme}://{credential_authority(c.server_url)}"
        return f"{origin}/projects/{quote(c.project, safe='')}/devices/{c.device_id}"

    def _target(self) -> tuple[str, str]:
        c = self._config.current
        if c.server_url is None or not c.project:
            raise EnrolmentError("Choose a server and project first.")
        problem = project_key_problem(c.project)
        if problem is not None:
            raise EnrolmentError(problem)
        return c.server_url, c.project

    def _device_id(self) -> UUID:
        device_id = self._config.current.device_id
        if device_id is None:
            raise EnrolmentError("This device is not enrolled.")
        return device_id

    async def _fetch_token(self) -> IssuedToken:
        server, project = self._target()
        key = await device_keys.load(self._store, secrets.device_key(server, project))
        if key is None:
            raise EnrolmentError("The device key is missing from the credential store; enrol again.")
        device_id = self._device_id()
        assertion = device_keys.device_assertion(key, device_id, server, self._clock())
        return await self._board.device_token(device_id, assertion)


def _clear_device(config: ClientConfig) -> None:
    config.device_id = config.fingerprint = None


def link_project(config: ConfigStore, project: str) -> None:
    """Keeps the project the board's approval linked. Another project than before is a new enrolment."""
    current = config.current.project
    if (current or "").upper() == project.upper():
        return
    if config.enrolment_key is not None:
        raise EnrolmentError(f"The approval linked project {project}, but this connection is for {current}.")

    def change(c: ClientConfig) -> None:
        c.project = project
        _clear_device(c)

    config.update(change)


# --- The projects of client.json ---------------------------------------------------------------------------------------


def find_project(config: ClientConfig, project: str) -> EnrolmentConfig | None:
    """The entry of another project than the first."""
    return next((p for p in config.projects if (p.project or "").upper() == project.upper()), None)


def add_project(store: ConfigStore, server: str, project: str, tenant: str | None, name: str | None) -> None:
    """Adds one more project, or the first one when client.json has none yet."""
    server = server.strip().rstrip("/")
    if not is_http_url(server):
        raise EnrolmentError("server must be the board's http(s) address, e.g. https://board.example.com")
    problem = project_key_problem(project)
    if problem is not None:
        raise EnrolmentError(problem)
    key = normalize_project_key(project)
    tenant, name = (tenant or "").strip() or None, (name or "").strip() or None

    def change(c: ClientConfig) -> None:
        if (c.project or "").upper() == key or find_project(c, key) is not None:
            raise EnrolmentError(f"this client already serves project {key}")
        if c.is_configured:
            c.projects.append(EnrolmentConfig(server=server, project=key, tenant=tenant, device_name=name))
            return
        c.server, c.project = server, key
        c.tenant, c.device_name = tenant or c.tenant, name or c.device_name

    store.update(change)


def remove_project(store: ConfigStore, project: str) -> EnrolmentConfig:
    """Removes another project from client.json and gives its entry back, to forget its secrets."""
    if (store.current.project or "").upper() == project.upper():
        raise EnrolmentError(
            f"{project} is this client's first project: change it on the settings page, "
            "or stop the client and edit client.json"
        )
    removed: list[EnrolmentConfig] = []

    def change(c: ClientConfig) -> None:
        entry = find_project(c, project)
        if entry is None:
            raise EnrolmentError(f"this client does not serve project {project}")
        removed.append(entry)
        c.projects = [p for p in c.projects if (p.project or "").upper() != project.upper()]

    store.update(change)
    return removed[0]


async def forget_secrets(store: CredentialStore, entry: EnrolmentConfig) -> None:
    """Deletes a removed project's device key, sign-in and agents' local MCP secrets."""
    if entry.server and entry.project and is_http_url(entry.server):
        await store.delete(secrets.device_key(entry.server, entry.project))
        await store.delete(secrets.refresh_token_key(entry.server, entry.key))
    for handle in entry.agents:
        await store.delete(secrets.agent_mcp_secret_key(handle, entry.key))
