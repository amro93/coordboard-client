"""The OS credential store: refresh tokens, device keys and local secrets. Nothing secret is ever written to a file.

Same stores, names and encodings as the .NET client (``Security/``), so each client reads what the other stored:
Windows Credential Manager with DPAPI, the macOS login keychain, the Linux Secret Service. There is no file fallback:
without a usable store the client says what is missing and stops (:func:`check_store`).
"""

from __future__ import annotations

import asyncio
import base64
import binascii
import contextlib
import hmac
import os
import secrets as random
import sys
from collections.abc import Awaitable, Callable, Sequence
from dataclasses import dataclass
from typing import Protocol

from coordboard_client import _windows
from coordboard_client.config import credential_authority


class CredentialStoreError(Exception):
    """The OS credential store refused, lost or can't read a secret. The message never holds the secret."""


class CredentialStore(Protocol):
    name: str
    requirements: str
    """What this store needs on this computer."""

    async def get(self, key: str) -> bytes | None: ...

    async def set(self, key: str, secret: bytes) -> None: ...

    async def delete(self, key: str) -> bool:
        """False when there was nothing to delete."""
        ...


async def get_text(store: CredentialStore, key: str) -> str | None:
    secret = await store.get(key)
    return None if secret is None else secret.decode()


async def set_text(store: CredentialStore, key: str, value: str) -> None:
    await store.set(key, value.encode())


# --- Credential names ------------------------------------------------------------------------------------------------

LOCAL_ADMIN_SECRET = "local-admin-secret"


def refresh_token_key(server: str, enrolment: str | None = None) -> str:
    """The sign-in of the first project, or of another project: each extra enrolment signs in on its own."""
    if enrolment is None:
        return f"coordboard/{credential_authority(server)}/refresh-token"
    return f"coordboard/enrolment/{_scrub(enrolment)}/refresh-token"


def device_key(server: str, project: str) -> str:
    return f"coordboard/{credential_authority(server)}/{project}/device-key"


def merge_credential_key(project: str, handle: str) -> str:
    return f"merge-cred:{project.upper()}:{handle}"


def cli_secret_key(port: int) -> str:
    return f"coordboard/local/{port}/cli-secret"


def kilo_session_password_key(project: str, handle: str) -> str:
    return f"coordboard/local/kilo-session/{project}/{handle}"


def agent_mcp_secret_key(handle: str, enrolment: str | None = None) -> str:
    if enrolment is None:
        return f"coordboard/local/agent-mcp-secret/{handle}"
    return f"coordboard/local/{_scrub(enrolment)}/agent-mcp-secret/{handle}"


def _scrub(enrolment: str) -> str:
    """An enrolment key ("https://board/tenant/PROJECT") as one segment of a credential name."""
    plain = enrolment.replace("https://", "").replace("http://", "")
    return "".join(c if c.isalpha() or c.isdecimal() or c in ".-_" else "_" for c in plain)


# --- Stores ----------------------------------------------------------------------------------------------------------


class InMemoryCredentialStore:
    """For tests."""

    name = "in-memory"
    requirements = "nothing"

    def __init__(self) -> None:
        self.items: dict[str, bytes] = {}

    async def get(self, key: str) -> bytes | None:
        return self.items.get(key)

    async def set(self, key: str, secret: bytes) -> None:
        self.items[_required(key)] = secret

    async def delete(self, key: str) -> bool:
        return self.items.pop(key, None) is not None


class WindowsCredentialStore:
    """Windows Credential Manager (generic credentials of this user on this machine), DPAPI-protected.

    A secret over the 2,560-byte limit is split; the first part holds the count and is written last, so a reader never
    sees a count whose parts are not there. With several processes writing at once, Credential Manager can refuse a
    write or not show a part it just accepted: a write is retried and read back, and a late part is read again.
    """

    name = "Windows Credential Manager (DPAPI)"
    requirements = "Windows Credential Manager for your user account"

    CHUNK = 2000
    ATTEMPTS = 10
    BACKOFF = 0.05
    _BUSY = (8, 14, 1450)  # out of memory or resources: what it answers under concurrent writes

    def __init__(
        self,
        prefix: str = "coordboard:",
        read: Callable[[str], bytes | None] = _windows.cred_read,
        write: Callable[[str, bytes], None] = _windows.cred_write,
        delete: Callable[[str], None] = _windows.cred_delete,
        dpapi: Callable[[bytes, bool], bytes] = _windows.dpapi,
        sleep: Callable[[float], Awaitable[None]] = asyncio.sleep,
    ) -> None:
        self._prefix = prefix
        self._read, self._write, self._delete, self._dpapi, self._sleep = read, write, delete, dpapi, sleep

    async def get(self, key: str) -> bytes | None:
        first = self._read(self._target(key, 0))
        if not first:
            return None
        parts = [first[1:]]
        for i in range(1, first[0]):
            parts.append(await self._read_part(key, i))
        return self._dpapi(b"".join(parts), False)

    async def set(self, key: str, secret: bytes) -> None:
        _required(key)
        protected = self._dpapi(secret, True)
        parts = [protected[i : i + self.CHUNK] for i in range(0, len(protected), self.CHUNK)] or [b""]
        if len(parts) > 200:
            raise CredentialStoreError(f"Credential '{key}' is too large.")
        old_count = self._part_count(key)
        for i in reversed(range(len(parts))):
            await self._write_kept(self._target(key, i), bytes([len(parts)]) + parts[0] if i == 0 else parts[i])
        for i in range(len(parts), old_count):
            self._delete(self._target(key, i))

    async def delete(self, key: str) -> bool:
        count = self._part_count(key)
        for i in range(count):
            self._delete(self._target(key, i))
        return count > 0

    def _target(self, key: str, part: int) -> str:
        return f"{self._prefix}{key}" + (f"#{part}" if part else "")

    def _part_count(self, key: str) -> int:
        first = self._read(self._target(key, 0))
        return first[0] if first else 0

    async def _read_part(self, key: str, part: int) -> bytes:
        for attempt in range(1, self.ATTEMPTS + 1):
            value = self._read(self._target(key, part))
            if value is not None:
                return value
            if attempt < self.ATTEMPTS:
                await self._sleep(self.BACKOFF * attempt)
        raise CredentialStoreError(f"Credential '{key}' is incomplete (part {part} missing).")

    async def _write_kept(self, target: str, blob: bytes) -> None:
        refused: _windows.WindowsApiError | None = None
        for attempt in range(1, self.ATTEMPTS + 1):
            try:
                self._write(target, blob)
                refused = None
                if self._read(target) == blob:
                    return
            except _windows.WindowsApiError as e:
                if e.code not in self._BUSY:
                    raise
                refused = e
            if attempt < self.ATTEMPTS:
                await self._sleep(self.BACKOFF * attempt)
        if refused is not None:
            raise CredentialStoreError(
                f"Credential Manager refused '{target}' {self.ATTEMPTS} times (error {refused.code}: it may be full)."
            ) from refused
        raise CredentialStoreError(f"Credential Manager did not keep '{target}' after {self.ATTEMPTS} writes.")


@dataclass(frozen=True)
class CommandResult:
    exit_code: int
    stdout: str = ""
    stderr: str = ""


CommandRunner = Callable[[str, Sequence[str], str | None], Awaitable[CommandResult]]
"""Runs a helper CLI: file name, arguments, stdin. Secrets go through stdin only, never the argument list."""


async def run_command(file_name: str, args: Sequence[str], stdin: str | None = None) -> CommandResult:
    pipe = asyncio.subprocess.PIPE
    process = await asyncio.create_subprocess_exec(file_name, *args, stdin=pipe, stdout=pipe, stderr=pipe)
    try:
        out, err = await process.communicate((stdin or "").encode())
    except asyncio.CancelledError:
        # A helper waiting on a locked keyring's prompt must not outlive the caller that gave up on it.
        with contextlib.suppress(ProcessLookupError):
            process.kill()
        await process.wait()
        raise
    return CommandResult(process.returncode or 0, out.decode(errors="replace"), err.decode(errors="replace"))


class MacKeychainCredentialStore:
    """The macOS login keychain through the ``security`` CLI (generic passwords, service "coordboard")."""

    name = "macOS Keychain"
    requirements = "the security tool and an unlocked login keychain"

    def __init__(self, run: CommandRunner = run_command) -> None:
        self._run = run

    async def get(self, key: str) -> bytes | None:
        r = await self._run("security", ["find-generic-password", "-s", "coordboard", "-a", key, "-w"], None)
        return _decode(key, r.stdout) if r.exit_code == 0 else None  # 44 = not found

    async def set(self, key: str, secret: bytes) -> None:
        if any(c in _required(key) for c in '"\n\r\\'):
            raise CredentialStoreError("Credential key contains characters the keychain command cannot take.")
        # `security -i` reads commands from stdin, so the secret never appears on a command line.
        encoded = base64.b64encode(secret).decode()
        command = f'add-generic-password -U -s coordboard -a "{key}" -l "coordboard {key}" -w {encoded}\n'
        r = await self._run("security", ["-i"], command)
        if r.exit_code != 0 or "error" in r.stderr.lower():
            raise CredentialStoreError(f"Keychain write failed: {r.stderr.strip()}")

    async def delete(self, key: str) -> bool:
        r = await self._run("security", ["delete-generic-password", "-s", "coordboard", "-a", key], None)
        return r.exit_code == 0


class SecretToolCredentialStore:
    """The Linux Secret Service through ``secret-tool`` (attributes service=coordboard, account=key).

    On a machine without secret-tool (a headless server) a read finds nothing and a write says what to install.
    """

    NOT_INSTALLED = (
        "secret-tool is not installed: install libsecret-tools (Debian/Ubuntu) or libsecret (Fedora) "
        "to keep client secrets in the Secret Service"
    )

    name = "Secret Service (secret-tool)"
    requirements = (
        "secret-tool (libsecret-tools on Debian and Ubuntu) and a running, unlocked Secret Service keyring "
        "such as GNOME Keyring or KDE Wallet in your session"
    )

    def __init__(self, run: CommandRunner = run_command) -> None:
        self._runner = run

    async def get(self, key: str) -> bytes | None:
        r = await self._run(["lookup", "service", "coordboard", "account", key])
        return _decode(key, r.stdout) if r.exit_code == 0 and r.stdout.strip() else None

    async def set(self, key: str, secret: bytes) -> None:
        args = ["store", f"--label=coordboard {_required(key)}", "service", "coordboard", "account", key]
        r = await self._run(args, base64.b64encode(secret).decode())
        if r.exit_code != 0:
            raise CredentialStoreError(f"secret-tool store failed: {r.stderr.strip()}")

    async def delete(self, key: str) -> bool:
        existed = await self.get(key) is not None
        r = await self._run(["clear", "service", "coordboard", "account", key])
        return existed and r.exit_code == 0

    async def _run(self, args: Sequence[str], stdin: str | None = None) -> CommandResult:
        try:
            return await self._runner("secret-tool", args, stdin)
        except (FileNotFoundError, PermissionError):
            return CommandResult(127, "", self.NOT_INSTALLED)


def _required(key: str) -> str:
    if not key:
        raise CredentialStoreError("A credential needs a name.")
    return key


def _decode(key: str, text: str) -> bytes:
    try:
        return base64.b64decode(text.strip(), validate=True)
    except binascii.Error:
        raise CredentialStoreError(f"Credential '{key}' was not stored by coordboard-client.") from None


def store_for_this_os() -> CredentialStore:
    if sys.platform == "win32":
        return WindowsCredentialStore()
    if sys.platform == "darwin":
        return MacKeychainCredentialStore()
    if sys.platform.startswith("linux"):
        return SecretToolCredentialStore()
    raise CredentialStoreError("No OS credential store is supported on this platform.")


async def check_store(store: CredentialStore, timeout: float = 60) -> str | None:
    """Saves, reads back and deletes a test secret. None when the store works, else what is wrong and what it needs."""
    key = f"coordboard/health-check/{os.getpid()}"  # per process: two clients starting together don't mix theirs
    probe = random.token_bytes(16)
    try:
        async with asyncio.timeout(timeout):
            await store.set(key, probe)
            back = await store.get(key)
            await store.delete(key)
        if back == probe:
            return None
        detail = "a test secret was saved but could not be read back (is the keyring locked?)"
    except TimeoutError:
        detail = f"it did not answer within {timeout:g} s (is the keyring locked, or waiting for an unlock prompt?)"
    except (CredentialStoreError, OSError) as e:
        detail = str(e)
    return f"The {store.name} could not be used: {detail.rstrip('.')}. coordboard-client needs {store.requirements}."


# --- Local secrets ---------------------------------------------------------------------------------------------------


@dataclass(frozen=True)
class LocalAdmin:
    """The local page's secret, which keeps its link working across restarts, and the CLI's secret for this port."""

    secret: str
    cli_secret: str

    def sign_in_link(self, port: int) -> str:
        return f"http://127.0.0.1:{port}/auth?t={self.secret}"

    def __repr__(self) -> str:
        return "LocalAdmin(...)"  # never the secrets, in a log or a traceback


async def load_or_create_local_admin(store: CredentialStore, port: int = 7788) -> LocalAdmin:
    return LocalAdmin(
        await _load_or_create(store, LOCAL_ADMIN_SECRET), await _load_or_create(store, cli_secret_key(port))
    )


async def load_or_create_agent_mcp_secret(store: CredentialStore, handle: str, enrolment: str | None = None) -> str:
    return await _load_or_create(store, agent_mcp_secret_key(handle, enrolment), prefix="cbs_")


async def _load_or_create(store: CredentialStore, key: str, prefix: str = "") -> str:
    saved = await get_text(store, key)
    if saved:
        return saved
    created = prefix + random.token_urlsafe(32)
    await set_text(store, key, created)
    return created


def same_secret(given: str | None, expected: str) -> bool:
    """Compares in constant time."""
    return given is not None and hmac.compare_digest(given.encode(), expected.encode())
