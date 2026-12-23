"""CB-877: enrolment through the device sign-in, against a fake board (CB-2236 TC1-TC4)."""

from __future__ import annotations

import asyncio
import contextlib
import json
import socket
from pathlib import Path
from uuid import UUID, uuid4

import httpx
import pytest

from coordboard_client import connect as command
from coordboard_client import device_keys, secrets
from coordboard_client.auth import NotSignedInError, SignIn
from coordboard_client.board import BoardApi, BoardError
from coordboard_client.cli import main
from coordboard_client.config import AgentLocalConfig, ClientConfig, ConfigStore
from coordboard_client.enrolment import Device
from coordboard_client.secrets import CredentialStoreError, InMemoryCredentialStore
from fake_board import DEVICE_CODE, REFRESH, SERVER, FakeBoard


@pytest.fixture(autouse=True)
def no_client_runs_here(monkeypatch: pytest.MonkeyPatch) -> None:
    """The machine that runs the tests may have a real client on the default port."""
    monkeypatch.setattr(command, "port_is_free", lambda port: True)


class Setup:
    def __init__(self, folder: Path) -> None:
        self.path = folder / "client.json"
        self.board = FakeBoard()
        self.credentials = InMemoryCredentialStore()

    def connect(self, *args: str, name: str = "connect", server: str = SERVER) -> int:
        given = ["--server", server, *args, "--config", str(self.path)]
        clock = self.board.clock
        return asyncio.run(command.connect(name, given, self.credentials, self.board.transport, clock, clock.sleep))

    @property
    def config(self) -> ClientConfig:
        return ConfigStore(self.path).current


@pytest.fixture
def setup(tmp_path: Path) -> Setup:
    return Setup(tmp_path)


def test_a_new_computer_is_enrolled_after_the_approval_in_a_browser(
    setup: Setup, capsys: pytest.CaptureFixture[str]
) -> None:
    setup.board.answers = ["authorization_pending", "authorization_pending", "slow_down"]
    assert setup.connect("--project", "cb", "--tenant", "root", "--name", "Office PC") == 0

    out, err = capsys.readouterr()
    assert err == ""
    assert "https://board.test/connect/verify\nEnter this code: 1234-5678\n" in out
    assert "Connected: project CB, agent coord-client-1 created by the board" in out
    assert setup.board.clock.waits == [5, 5, 10]

    form = setup.board.forms("/connect/device")[0]
    assert form == {
        "client_id": "coordboard-client",
        "scope": "openid profile offline_access coord.client",
        "project": "CB",
        "tenant": "root",
        "device_name": "Office PC",
    }
    config = setup.config
    ((device_id, (_, public_key)),) = setup.board.devices.items()
    assert (config.server, config.project, config.tenant) == (SERVER, "CB", "root")
    assert (config.device_id, config.device_name, config.fingerprint) == (device_id, "Office PC", "f" * 64)
    assert setup.board.homes == [{"handle": "coord-client-1", "home_device": str(device_id)}]
    assert all(r.headers["tenant"] == "root" for r in setup.board.requests[1:])

    key = asyncio.run(device_keys.load(setup.credentials, "coordboard/board.test/CB/device-key"))
    assert key is not None
    assert device_keys.public_key_spki(key) == public_key
    assert setup.credentials.items["coordboard/board.test/refresh-token"] == REFRESH.encode()


def test_no_secret_is_in_client_json_or_the_output(setup: Setup, capsys: pytest.CaptureFixture[str]) -> None:
    setup.connect("--project", "CB")
    shown = setup.path.read_text("utf-8") + "".join(capsys.readouterr())
    for secret in (REFRESH, DEVICE_CODE, "eyJ", *(s.decode("latin-1") for s in setup.credentials.items.values())):
        assert secret not in shown
    assert [p.name for p in setup.path.parent.iterdir()] == ["client.json"]


@pytest.mark.parametrize(
    ("code", "message"),
    [
        ("access_denied", "The sign-in was denied in the browser (access_denied)"),
        ("expired_token", "The code expired before it was approved (expired_token)"),
        ("invalid_grant", "The code is no longer valid (invalid_grant)"),
    ],
)
def test_a_refused_code_says_why_and_enrols_nothing(
    setup: Setup, capsys: pytest.CaptureFixture[str], code: str, message: str
) -> None:
    setup.board.answers = ["authorization_pending", code]
    assert setup.connect("--project", "CB") == 1
    assert capsys.readouterr().err == f"Device sign-in failed: {message}. Run connect again for a new code.\n"
    assert (setup.board.devices, setup.credentials.items, setup.config.device_id) == ({}, {}, None)


def test_a_code_nobody_approves_expires_on_this_side_too(setup: Setup, capsys: pytest.CaptureFixture[str]) -> None:
    setup.board.answers = ["authorization_pending"] * 1000
    assert setup.connect("--project", "CB") == 1
    assert "(expired_token)" in capsys.readouterr().err
    assert sum(setup.board.clock.waits) == 600


def test_a_board_that_deploys_during_the_approval_does_not_cost_the_code(
    setup: Setup, capsys: pytest.CaptureFixture[str]
) -> None:
    setup.board.answers = [502, httpx.ReadError("reset")]
    assert setup.connect("--project", "CB") == 0
    out = capsys.readouterr().out
    assert "The board answered 502; trying again in 10 s." in out
    assert "The board can't be reached; trying again in 15 s." in out


def test_an_unknown_refusal_is_shown_as_the_board_said_it(setup: Setup, capsys: pytest.CaptureFixture[str]) -> None:
    setup.board.answers = ["invalid_client"]
    assert setup.connect("--project", "CB") == 1
    assert "POST /connect/token → 400: about invalid_client" in capsys.readouterr().err


def test_a_board_without_device_sign_in_says_so(setup: Setup, capsys: pytest.CaptureFixture[str]) -> None:
    setup.board.device_flow = False
    assert setup.connect("--project", "CB") == 1
    assert "does not offer device sign-in" in capsys.readouterr().err


def test_a_device_that_waits_for_an_admin_names_the_page(setup: Setup, capsys: pytest.CaptureFixture[str]) -> None:
    setup.board.enrol_status = "pending"
    assert setup.connect("--project", "CB") == 0
    assert (
        f"approves this device here: {SERVER}/projects/CB/devices/{setup.config.device_id}" in capsys.readouterr().out
    )


def test_the_approval_may_choose_the_project(setup: Setup) -> None:
    assert setup.connect() == 0
    assert "project" not in setup.board.forms("/connect/device")[0]
    assert setup.config.project == "CB"
    assert "coordboard/board.test/CB/device-key" in setup.credentials.items


def test_an_approval_without_an_agent_still_enrols(setup: Setup, capsys: pytest.CaptureFixture[str]) -> None:
    setup.board.claims = {}
    assert setup.connect("--project", "CB") == 0
    assert "no agent was linked" in capsys.readouterr().out
    assert (len(setup.board.devices), setup.board.homes) == (1, [])


def test_connecting_again_keeps_the_enrolled_device(setup: Setup) -> None:
    setup.connect("--project", "CB")
    before = setup.config
    assert setup.connect("--project", "CB") == 0
    assert setup.config == before
    assert len(setup.board.devices) == 1


def test_a_device_whose_key_is_gone_is_enrolled_again(setup: Setup) -> None:
    setup.connect("--project", "CB")
    first = setup.config.device_id
    del setup.credentials.items["coordboard/board.test/CB/device-key"]
    assert setup.connect("--project", "CB") == 0
    assert setup.config.device_id not in (None, first)
    assert len(setup.board.devices) == 2


@pytest.mark.parametrize("status", ["revoked", "rejected"])
def test_a_device_the_board_ended_is_enrolled_again_with_a_new_key(setup: Setup, status: str) -> None:
    setup.connect("--project", "CB")
    first = setup.config.device_id
    assert first is not None
    old_key = setup.board.devices[first][1]
    setup.board.devices[first] = (status, old_key)
    assert setup.connect("--project", "CB") == 0
    second = setup.config.device_id
    assert second not in (None, first)
    assert second is not None
    assert setup.board.devices[second][1] != old_key


def test_another_clients_enrolled_key_is_not_replaced(setup: Setup, capsys: pytest.CaptureFixture[str]) -> None:
    """A second client.json for the same project shares the credential name: the board refuses, the key stays."""
    setup.connect("--project", "CB")
    key = setup.credentials.items["coordboard/board.test/CB/device-key"]
    setup.path = setup.path.with_name("other.json")
    assert setup.connect("--project", "CB") == 1
    assert "this key is already enrolled" in capsys.readouterr().err
    assert setup.credentials.items["coordboard/board.test/CB/device-key"] == key


def test_another_board_is_another_device(setup: Setup) -> None:
    ConfigStore(setup.path, ClientConfig(server="https://old.test", project="CB", device_id=uuid4())).update(
        lambda c: None
    )
    assert setup.connect("--project", "CB") == 0
    assert list(setup.board.devices) == [setup.config.device_id]


def test_one_more_project_has_its_own_device_and_sign_in(setup: Setup, capsys: pytest.CaptureFixture[str]) -> None:
    setup.connect("--project", "CB")
    first = setup.config
    setup.board.claims = {"project": "TWO", "agent": "two-1"}
    assert setup.connect("--project", "two", name="connect") == 2
    assert "connect --add --server https://board.test --project TWO" in capsys.readouterr().err
    assert setup.config == first

    assert setup.connect("--add", "--project", "two", "--tenant", "acme") == 0
    assert "TWO added: this client now serves CB, TWO." in capsys.readouterr().out
    config = setup.config
    (entry,) = config.projects
    assert (config.project, config.device_id) == ("CB", first.device_id)
    assert (entry.project, entry.tenant) == ("TWO", "acme")
    assert entry.device_id not in (None, first.device_id)
    assert {
        "coordboard/board.test/TWO/device-key",
        "coordboard/enrolment/board.test_acme_TWO/refresh-token",
    } <= set(setup.credentials.items)

    secrets_before = set(setup.credentials.items)
    asyncio.run(secrets.load_or_create_agent_mcp_secret(setup.credentials, "two-1", entry.key))
    view = ConfigStore(setup.path).for_enrolment(entry.key)
    view.update(lambda c: c.agents.update({"two-1": AgentLocalConfig()}))
    args = ["--project", "TWO", "--config", str(setup.path)]
    assert asyncio.run(command.remove(args, setup.credentials)) == 0
    assert setup.config.projects == []
    assert set(setup.credentials.items) == {k for k in secrets_before if "TWO" not in k}
    assert asyncio.run(command.remove(args, setup.credentials)) == 2
    assert asyncio.run(command.remove(["--project", "CB", *args[2:]], setup.credentials)) == 2
    assert "this client's first project" in capsys.readouterr().err


def test_an_approval_for_another_project_is_not_put_on_an_added_one(
    setup: Setup, capsys: pytest.CaptureFixture[str]
) -> None:
    setup.connect("--project", "CB")
    assert setup.connect("--add", "--project", "TWO") == 1
    assert "linked project CB, but this connection is for TWO" in capsys.readouterr().err
    assert len(setup.board.devices) == 1


@pytest.mark.parametrize(
    ("args", "message"),
    [
        (["connect"], "connect needs --server URL."),
        (["enroll", "--server", SERVER], "enroll needs --server URL and --project KEY."),
        (["connect", "--add", "--server", SERVER], "connect needs --server URL and --project KEY."),
        (["connect", "--server", "board.test"], "--server must be the board's http(s) address"),
        (["connect", "--server", "http://"], "--server must be the board's http(s) address"),
        (["connect", "--server", SERVER, "--project", "EXP-ENS"], '"EXP-ENS" is not a valid project key'),
        (["connect", "--server", SERVER, "--port", "80"], "--port must be a number from 1024 to 65535 (got '80')."),
        (["connect", "--server", SERVER, "--port"], "--port needs a number from 1024 to 65535."),
        (["remove"], "remove needs --project KEY."),
    ],
)
def test_wrong_options_stop_before_anything_is_saved(
    args: list[str], message: str, tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    path = tmp_path / "client.json"
    given = [args[0], "--config", str(path), *args[1:]]
    assert main(given) == 2
    assert message in capsys.readouterr().err
    assert not path.exists()


def test_a_broken_client_json_stops_with_its_name(setup: Setup, capsys: pytest.CaptureFixture[str]) -> None:
    setup.path.write_text("{", "utf-8")
    assert setup.connect("--project", "CB") == 2
    assert f"{setup.path} is not valid JSON" in capsys.readouterr().err
    assert setup.board.requests == []


def test_an_unusable_credential_store_stops_before_the_sign_in(
    setup: Setup, capsys: pytest.CaptureFixture[str]
) -> None:
    class Broken(InMemoryCredentialStore):
        async def set(self, key: str, secret: bytes) -> None:
            raise CredentialStoreError("locked.")

    setup.credentials = Broken()
    assert setup.connect("--project", "CB") == 2
    assert "could not be used: locked. coordboard-client needs" in capsys.readouterr().err
    assert setup.board.requests == []


def test_a_running_client_does_the_sign_in_itself(
    setup: Setup, capsys: pytest.CaptureFixture[str], monkeypatch: pytest.MonkeyPatch
) -> None:
    async def running(port: int) -> bool:
        return True

    monkeypatch.setattr(command, "is_coordboard_client", running)
    assert setup.connect("--project", "CB") == 0
    assert "already running on http://127.0.0.1:7788" in capsys.readouterr().out
    assert (setup.config.project, setup.board.requests) == ("CB", [])
    assert setup.connect("--project", "CB", "--port", "7001") == 2


def test_the_port_is_saved_unless_another_program_uses_it(setup: Setup, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.undo()
    with socket.socket() as taken:
        taken.bind(("127.0.0.1", 0))
        taken.listen()
        port = taken.getsockname()[1]
        assert not command.port_is_free(port)
        monkeypatch.setattr(command, "is_coordboard_client", lambda p: asyncio.sleep(0, False))
        assert setup.connect("--project", "CB", "--port", str(port)) == 2
        assert not setup.path.exists()
    monkeypatch.setattr(command, "port_is_free", lambda p: True)
    assert setup.connect("--project", "CB", "--port", str(port)) == 0
    assert setup.config.port == port


def test_status_rotation_and_an_ended_sign_in(setup: Setup) -> None:
    setup.connect("--project", "CB")
    store, clock = ConfigStore(setup.path), setup.board.clock

    async def run() -> None:
        async with BoardApi(store, setup.board.transport, clock.sleep) as board:
            sign_in = SignIn(board, store, setup.credentials, clock, clock.sleep)
            device = Device(board, store, sign_in, setup.credentials, clock)
            assert await device.status() == "approved"
            old = setup.credentials.items["coordboard/board.test/CB/device-key"]
            assert await device.rotate() == "e" * 64
            assert store.current.fingerprint == "e" * 64
            assert setup.credentials.items["coordboard/board.test/CB/device-key"] != old
            assert await device.status() == "approved"

            device_id = store.current.device_id
            assert device_id is not None
            setup.board.devices[device_id] = ("revoked", setup.board.devices[device_id][1])
            clock.now += 3600
            assert await device.status() == "revoked", "the person's read says why the device is refused"

            setup.board.refresh_tokens.clear()
            clock.now += 3600
            with pytest.raises(NotSignedInError):
                await sign_in.access_token()
            assert "coordboard/board.test/refresh-token" not in setup.credentials.items
            assert "coordboard/board.test/CB/device-key" in setup.credentials.items
            assert await device.status() == "error"
            assert "sign in and enrol this device again" in str(device.last_error)

    asyncio.run(run())


def test_calls_are_retried_only_when_that_is_safe() -> None:
    sent: list[str] = []
    answers: list[httpx.Response | Exception] = []

    def answer(request: httpx.Request) -> httpx.Response:
        sent.append(request.method)
        following = answers.pop(0)
        if isinstance(following, Exception):
            raise following
        return following

    async def nothing(_: float) -> None:
        return None

    async def call(get: bool, *given: httpx.Response | Exception) -> int:
        sent.clear()
        answers[:] = given
        store = ConfigStore(None, ClientConfig(server=SERVER, project="CB"))
        async with BoardApi(store, httpx.MockTransport(answer), nothing) as board:
            with contextlib.suppress(BoardError, httpx.TransportError):
                await (board.device_status("t", "CB", UUID(int=1)) if get else board.call_tool("t", "CB", "x", {}))
        return len(sent)

    ok = httpx.Response(200, json={"status": "approved"})
    assert asyncio.run(call(True, httpx.Response(503), httpx.ReadError("x"), ok)) == 3
    assert asyncio.run(call(True, *[httpx.Response(500)] * 9)) == 6
    assert asyncio.run(call(True, httpx.Response(404), ok)) == 1
    assert asyncio.run(call(False, httpx.Response(503), ok)) == 1
    assert asyncio.run(call(False, httpx.Response(503, headers={"Retry-After": "1"}), ok)) == 2
    assert asyncio.run(call(False, httpx.ReadError("x"), ok)) == 1
    assert asyncio.run(call(False, httpx.ConnectError("x"), ok)) == 2


@pytest.mark.parametrize(
    ("response", "message"),
    [
        (httpx.Response(200, text="<html>"), "not a JSON object"),
        (httpx.Response(200, json={}), "the answer has no status"),
        (httpx.Response(403, json={"detail": "The coordboard client cannot do this"}), "in your browser, signed in"),
        (httpx.Response(400, json={"title": "Bad", "detail": "x" * 400}), "→ 400: " + "x" * 300 + "…"),
        (httpx.Response(404, text="gone"), "→ 404: Not Found"),
    ],
)
def test_a_bad_answer_becomes_a_plain_message(response: httpx.Response, message: str) -> None:
    async def run() -> None:
        store = ConfigStore(None, ClientConfig(server=SERVER, project="CB"))
        async with BoardApi(store, httpx.MockTransport(lambda _: response)) as board:
            await board.device_status("bearer-secret", "CB", UUID(int=1))

    with pytest.raises(BoardError) as e:
        asyncio.run(run())
    assert message in str(e.value)
    assert "bearer-secret" not in str(e.value)


def test_client_json_stays_readable_json(setup: Setup) -> None:
    setup.connect("--project", "CB", "--name", "Büro")
    assert json.loads(setup.path.read_text("ascii"))["deviceName"] == "Büro"
