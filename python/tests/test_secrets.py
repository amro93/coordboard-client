from __future__ import annotations

import asyncio
import base64
import os
import sys
from collections.abc import Sequence
from typing import Any
from uuid import uuid4

import pytest

from coordboard_client import _windows
from coordboard_client.secrets import (
    CommandResult,
    CredentialStore,
    CredentialStoreError,
    InMemoryCredentialStore,
    LocalAdmin,
    MacKeychainCredentialStore,
    SecretToolCredentialStore,
    WindowsCredentialStore,
    agent_mcp_secret_key,
    check_store,
    cli_secret_key,
    device_key,
    get_text,
    kilo_session_password_key,
    load_or_create_agent_mcp_secret,
    load_or_create_local_admin,
    merge_credential_key,
    refresh_token_key,
    run_command,
    same_secret,
    set_text,
    store_for_this_os,
)

windows_only = pytest.mark.skipif(sys.platform != "win32", reason="Windows only")


def real_stores() -> list[Any]:
    return ["memory", pytest.param("windows", marks=windows_only)]


def create(kind: str) -> CredentialStore:
    return WindowsCredentialStore("coordboard-test:") if kind == "windows" else InMemoryCredentialStore()


@pytest.mark.parametrize("kind", real_stores())
def test_round_trips_overwrites_and_deletes(kind: str) -> None:
    async def run() -> None:
        store, key = create(kind), f"tests/{uuid4().hex}"
        try:
            assert await store.get(key) is None
            await set_text(store, key, "secret-1 ü")
            assert await get_text(store, key) == "secret-1 ü"
            await set_text(store, key, "secret-2")
            assert await get_text(store, key) == "secret-2"
            assert await store.delete(key)
            assert await store.get(key) is None
            assert not await store.delete(key)
        finally:
            await store.delete(key)

    asyncio.run(run())


@pytest.mark.parametrize("kind", real_stores())
def test_holds_large_and_empty_secrets_and_shrinks_cleanly(kind: str) -> None:
    async def run() -> None:
        store, key, big = create(kind), f"tests/{uuid4().hex}", os.urandom(7000)
        try:
            for secret in (big, b"\x01\x02\x03", b""):
                await store.set(key, secret)
                assert await store.get(key) == secret
        finally:
            await store.delete(key)

    asyncio.run(run())


@windows_only
def test_the_windows_blob_is_dpapi_protected_and_split() -> None:
    async def run() -> None:
        store, key = WindowsCredentialStore("coordboard-test:"), f"tests/{uuid4().hex}"
        try:
            await store.set(key, b"plain-text-secret" * 300)
            first = _windows.cred_read(f"coordboard-test:{key}")
            assert first is not None
            assert first[0] == 3
            assert b"plain-text-secret" not in first
            assert _windows.cred_read(f"coordboard-test:{key}#2") is not None
            await store.set(key, b"small")
            assert _windows.cred_read(f"coordboard-test:{key}#1") is None
        finally:
            await store.delete(key)

    asyncio.run(run())


class FlakyCredentialManager:
    """Refuses some writes and shows some parts only after a while, like the real one under concurrent writes."""

    def __init__(self) -> None:
        self.items: dict[str, bytes] = {}
        self.refuse_writes = 0
        self.refuse_code = 8
        self.hidden_reads: dict[str, int] = {}
        self.lose_writes = False
        self.waits: list[float] = []

    def store(self) -> WindowsCredentialStore:
        return WindowsCredentialStore(
            "t:",
            self._read,
            self._write,
            self._delete,
            lambda data, _: bytes(b ^ 0x5A for b in data),
            self._sleep,
        )

    async def _sleep(self, seconds: float) -> None:
        self.waits.append(seconds)

    def _read(self, target: str) -> bytes | None:
        left = self.hidden_reads.get(target, 0)
        if left > 0:
            self.hidden_reads[target] = left - 1
            return None
        return self.items.get(target)

    def _delete(self, target: str) -> None:
        self.items.pop(target, None)

    def _write(self, target: str, blob: bytes) -> None:
        if self.refuse_writes > 0:
            self.refuse_writes -= 1
            raise _windows.WindowsApiError(self.refuse_code, "refused")
        if not self.lose_writes:
            self.items[target] = blob


def test_a_refused_write_is_retried_and_read_back() -> None:
    manager = FlakyCredentialManager()
    manager.refuse_writes = 2
    manager.hidden_reads["t:k"] = 2  # the part count first, then the read-back once
    store = manager.store()
    asyncio.run(set_text(store, "k", "secret"))
    assert asyncio.run(get_text(store, "k")) == "secret"
    assert manager.waits == pytest.approx([0.05, 0.1, 0.15])


def test_a_late_part_is_read_again_and_a_missing_one_is_an_error() -> None:
    manager = FlakyCredentialManager()
    store = manager.store()
    asyncio.run(store.set("k", b"x" * 5000))
    manager.hidden_reads["t:k#2"] = 3
    assert asyncio.run(store.get("k")) == b"x" * 5000
    del manager.items["t:k#1"]
    with pytest.raises(CredentialStoreError, match="incomplete"):
        asyncio.run(store.get("k"))


def test_a_store_that_keeps_refusing_or_losing_writes_is_an_error() -> None:
    manager = FlakyCredentialManager()
    manager.refuse_writes = 100
    with pytest.raises(CredentialStoreError, match="refused 't:k' 10 times"):
        asyncio.run(manager.store().set("k", b"x"))
    assert sum(manager.waits) == pytest.approx(2.25)
    manager.refuse_writes, manager.lose_writes = 0, True
    with pytest.raises(CredentialStoreError, match="did not keep"):
        asyncio.run(manager.store().set("k", b"x"))
    manager.refuse_writes, manager.refuse_code = 1, 5
    with pytest.raises(_windows.WindowsApiError):
        asyncio.run(manager.store().set("k", b"x"))


class FakeRunner:
    def __init__(self, *results: CommandResult | Exception) -> None:
        self.results = list(results)
        self.calls: list[tuple[str, list[str], str | None]] = []

    async def __call__(self, file_name: str, args: Sequence[str], stdin: str | None) -> CommandResult:
        self.calls.append((file_name, list(args), stdin))
        result = self.results.pop(0)
        if isinstance(result, Exception):
            raise result
        return result


SECRET = b"\x00\xffvery secret"
ENCODED = base64.b64encode(SECRET).decode()


def test_the_keychain_gets_the_secret_through_stdin() -> None:
    runner = FakeRunner(CommandResult(0), CommandResult(0, ENCODED + "\n"), CommandResult(44), CommandResult(0))
    store = MacKeychainCredentialStore(runner)
    asyncio.run(store.set("coordboard/h/refresh-token", SECRET))
    assert asyncio.run(store.get("k")) == SECRET
    assert asyncio.run(store.get("k")) is None
    assert asyncio.run(store.delete("k"))
    assert runner.calls[0] == (
        "security",
        ["-i"],
        'add-generic-password -U -s coordboard -a "coordboard/h/refresh-token" '
        f'-l "coordboard coordboard/h/refresh-token" -w {ENCODED}\n',
    )
    assert runner.calls[1][1] == ["find-generic-password", "-s", "coordboard", "-a", "k", "-w"]
    assert all(ENCODED not in " ".join(args) for _, args, _ in runner.calls)


@pytest.mark.parametrize("result", [CommandResult(1, "", "locked"), CommandResult(0, "", "Error: locked")])
def test_a_refused_keychain_write_is_an_error(result: CommandResult) -> None:
    with pytest.raises(CredentialStoreError, match="Keychain write failed") as e:
        asyncio.run(MacKeychainCredentialStore(FakeRunner(result)).set("k", SECRET))
    assert ENCODED not in str(e.value)


def test_a_keychain_name_can_not_inject_a_command() -> None:
    runner = FakeRunner()
    with pytest.raises(CredentialStoreError):
        asyncio.run(MacKeychainCredentialStore(runner).set('k" -w x\n', SECRET))
    assert runner.calls == []


def test_secret_tool_gets_the_secret_through_stdin() -> None:
    runner = FakeRunner(
        CommandResult(0), CommandResult(0, ENCODED), CommandResult(1), CommandResult(1), CommandResult(0)
    )
    store = SecretToolCredentialStore(runner)
    asyncio.run(store.set("k", SECRET))
    assert asyncio.run(store.get("k")) == SECRET
    assert asyncio.run(store.get("k")) is None
    assert not asyncio.run(store.delete("k"))
    assert runner.calls[0] == (
        "secret-tool",
        ["store", "--label=coordboard k", "service", "coordboard", "account", "k"],
        ENCODED,
    )
    assert runner.calls[1][1] == ["lookup", "service", "coordboard", "account", "k"]
    assert runner.calls[4][1] == ["clear", "service", "coordboard", "account", "k"]


def test_a_machine_without_secret_tool_says_what_to_install_and_has_no_file_fallback() -> None:
    store = SecretToolCredentialStore(FakeRunner(*[FileNotFoundError("secret-tool")] * 3))
    assert asyncio.run(store.get("k")) is None
    with pytest.raises(CredentialStoreError, match="install libsecret-tools"):
        asyncio.run(store.set("k", SECRET))
    problem = asyncio.run(check_store(store))
    assert problem is not None
    assert "install libsecret-tools" in problem
    assert "coordboard-client needs secret-tool" in problem


def test_a_foreign_entry_under_our_name_is_an_error_without_its_content() -> None:
    with pytest.raises(CredentialStoreError) as e:
        asyncio.run(SecretToolCredentialStore(FakeRunner(CommandResult(0, "not base64!"))).get("k"))
    assert "not base64" not in str(e.value)


def test_the_health_check_leaves_nothing_behind() -> None:
    store = InMemoryCredentialStore()
    assert asyncio.run(check_store(store)) is None
    assert store.items == {}


def test_the_health_check_names_a_store_that_hangs_or_forgets() -> None:
    class Hanging(InMemoryCredentialStore):
        async def set(self, key: str, secret: bytes) -> None:
            await asyncio.sleep(30)

    class Forgetting(InMemoryCredentialStore):
        async def get(self, key: str) -> bytes | None:
            return None

    assert "did not answer within 0.01 s" in str(asyncio.run(check_store(Hanging(), timeout=0.01)))
    assert "could not be read back" in str(asyncio.run(check_store(Forgetting())))


def test_the_command_runner_passes_stdin_and_stops_a_helper_that_hangs() -> None:
    async def run() -> None:
        echo = "import sys; print(sys.stdin.read().upper()); print('e', file=sys.stderr); sys.exit(3)"
        r = await run_command(sys.executable, ["-c", echo], "abc")
        assert (r.exit_code, r.stdout.strip(), r.stderr.strip()) == (3, "ABC", "e")
        with pytest.raises(TimeoutError):
            async with asyncio.timeout(0.5):
                await run_command(sys.executable, ["-c", "import time; time.sleep(60)"])

    asyncio.run(asyncio.wait_for(run(), 20))


def test_credential_names_are_the_dotnet_ones() -> None:
    # The values the .NET CredentialKeys gives for the projects of the full fixture.
    first, second = "https://board.example.com/acme/CB", "http://localhost:8080/-/XY"
    assert refresh_token_key("https://h:443") == "coordboard/h/refresh-token"
    assert refresh_token_key("https://h:8443/") == "coordboard/h:8443/refresh-token"
    assert refresh_token_key("x", first) == "coordboard/enrolment/board.example.com_acme_CB/refresh-token"
    assert refresh_token_key("x", second) == "coordboard/enrolment/localhost_8080_-_XY/refresh-token"
    assert device_key("https://Board.example.com/", "cb") == "coordboard/board.example.com/cb/device-key"
    assert device_key("http://H:80/x", "P") == "coordboard/h/P/device-key"
    assert agent_mcp_secret_key("h") == "coordboard/local/agent-mcp-secret/h"
    assert agent_mcp_secret_key("h", second) == "coordboard/local/localhost_8080_-_XY/agent-mcp-secret/h"
    assert cli_secret_key(7788) == "coordboard/local/7788/cli-secret"
    assert merge_credential_key("cb", "gh") == "merge-cred:CB:gh"
    assert kilo_session_password_key("CB", "k") == "coordboard/local/kilo-session/CB/k"


def test_local_secrets_are_created_once() -> None:
    async def run() -> None:
        store = InMemoryCredentialStore()
        admin = await load_or_create_local_admin(store, 7001)
        assert set(store.items) == {"local-admin-secret", "coordboard/local/7001/cli-secret"}
        assert await load_or_create_local_admin(store, 7001) == admin
        other_port = await load_or_create_local_admin(store, 7002)
        assert (other_port.secret == admin.secret, other_port.cli_secret == admin.cli_secret) == (True, False)
        assert admin.sign_in_link(7001) == f"http://127.0.0.1:7001/auth?t={admin.secret}"
        mcp = await load_or_create_agent_mcp_secret(store, "kilo")
        assert mcp.startswith("cbs_")
        assert await load_or_create_agent_mcp_secret(store, "kilo") == mcp
        assert await load_or_create_agent_mcp_secret(store, "kilo", "https://b/-/X") != mcp

    asyncio.run(run())


def test_secrets_are_not_shown_and_compared_whole() -> None:
    assert "s3cret" not in repr(LocalAdmin("s3cret", "s3cret"))
    assert same_secret("aü", "aü")
    assert not same_secret("a", "b")
    assert not same_secret(None, "b")


def test_this_os_has_its_store() -> None:
    expected = {"win32": WindowsCredentialStore, "darwin": MacKeychainCredentialStore}
    assert isinstance(store_for_this_os(), expected.get(sys.platform, SecretToolCredentialStore))
