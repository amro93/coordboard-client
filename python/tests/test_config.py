"""CB-877: client.json is the .NET client's file. The fixtures were written by the .NET ConfigStore."""

from __future__ import annotations

import asyncio
import json
import os
import sys
from pathlib import Path
from uuid import UUID

import pytest

from coordboard_client.config import (
    AgentLocalConfig,
    ClientConfig,
    ConfigError,
    ConfigStore,
    EnrolmentConfig,
    credential_authority,
    default_path,
    effective_worktrees_root,
)

FIXTURES = Path(__file__).parent / "fixtures"


def fixture_text(name: str) -> str:
    return (FIXTURES / name).read_text("utf-8").replace("\r\n", "\n")


@pytest.mark.parametrize("name", ["dotnet-client-minimal.json", "dotnet-client-full.json"])
def test_a_dotnet_client_json_is_read_and_written_back_unchanged(name: str, tmp_path: Path) -> None:
    text = fixture_text(name)
    assert ClientConfig.from_json(text).to_json(newline="\n") == text

    path = tmp_path / "client.json"
    path.write_bytes(text.replace("\n", os.linesep).encode())
    before = path.read_bytes()
    store = ConfigStore(path)
    assert path.read_bytes() == before, "reading never writes"
    store.update(lambda c: None)
    assert path.read_bytes() == before


def test_every_field_of_the_full_file_is_understood() -> None:
    config = ClientConfig.from_json(fixture_text("dotnet-client-full.json"))
    assert config.extra == {}
    assert config.device_id == UUID("0191a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b")
    assert config.device_name == "Büro <PC> & \"Amt\" + 'x' `y` 😀 \x7f\u2028\t/\\"
    assert config.port == 7799
    assert config.adapters["claude-code"].resume_after_stop is False
    assert config.agents["Kilo-Dev"].kilo_session_port == 4096
    assert config.agents["attached"].is_attached_only
    assert not config.agents["plain"].is_attached_only
    assert config.merge_worker.credential_handle == "gh-main"
    assert [p.key for p in config.projects] == ["https://board.example.com/acme/CB", "http://localhost:8080/-/XY"]


def test_defaults_match_the_dotnet_client() -> None:
    config = ClientConfig(server="https://board.example.com", project="BIM")
    assert config.to_json(newline="\n") == fixture_text("dotnet-client-minimal.json")


def test_reading_is_as_lenient_as_dotnet() -> None:
    config = ClientConfig.from_json('{"PORT": "7790", "Server": "x", "agents": null, "tenant": null}')
    assert (config.port, config.server, config.agents, config.tenant) == (7790, "x", {}, None)


@pytest.mark.parametrize(
    "text",
    [
        "{",
        "[]",
        "null",
        '{"port": true}',
        '{"port": 1.5}',
        '{"port": null}',
        '{"port": 99999999999}',
        '{"deviceId": "nope"}',
        '{"deviceId": "0191a2b3c4d57e6f8a9b0c1d2e3f4a5b"}',
        '{"agents": []}',
        '{"agents": {"a": 1}}',
        '{"server": 5}',
        '{"x": NaN}',
        "[" * 100000,
    ],
)
def test_a_broken_file_is_refused_and_never_overwritten(text: str, tmp_path: Path) -> None:
    path = tmp_path / "client.json"
    path.write_text(text, "utf-8")
    with pytest.raises(ConfigError, match="is not valid JSON: fix or remove it"):
        ConfigStore(path)
    assert path.read_text("utf-8") == text


def test_a_missing_or_empty_file_is_a_new_config(tmp_path: Path) -> None:
    assert ConfigStore(tmp_path / "none.json").current.port == 7788
    (tmp_path / "empty.json").write_text(" \n", "utf-8")
    assert not ConfigStore(tmp_path / "empty.json").current.is_configured


def test_a_byte_order_mark_is_accepted(tmp_path: Path) -> None:
    path = tmp_path / "client.json"
    path.write_text('{"project": "BÜ"}', "utf-8-sig")
    assert ConfigStore(path).current.project == "BÜ"


def test_keys_this_client_does_not_know_are_kept(tmp_path: Path) -> None:
    path = tmp_path / "client.json"
    path.write_text('{"newer": {"a": [1, 2.5]}, "agents": {"k": {"future": "x"}}}', "utf-8")
    ConfigStore(path).update(lambda c: setattr(c, "port", 7001))
    saved = json.loads(path.read_text("utf-8"))
    assert saved["newer"] == {"a": [1, 2.5]}
    assert saved["agents"]["k"]["future"] == "x"
    assert saved["port"] == 7001


def test_update_creates_the_folder_and_leaves_no_temporary_file(tmp_path: Path) -> None:
    path = tmp_path / "a" / "b" / "client.json"
    ConfigStore(path).update(lambda c: setattr(c, "project", "CB"))
    assert [p.name for p in path.parent.iterdir()] == ["client.json"]


def test_a_failed_change_saves_nothing(tmp_path: Path) -> None:
    path = tmp_path / "client.json"
    store = ConfigStore(path)

    def change(config: ClientConfig) -> None:
        config.port = 1
        raise RuntimeError("stop")

    with pytest.raises(RuntimeError):
        store.update(change)
    assert store.current.port == 7788
    assert not path.exists()


def test_a_hand_edit_is_kept_by_the_next_update(tmp_path: Path) -> None:
    path = tmp_path / "client.json"
    store = ConfigStore(path)
    store.update(lambda c: setattr(c, "project", "CB"))
    path.write_text('{"project": "CB", "port": 7999}', "utf-8")
    store.update(lambda c: setattr(c, "tenant", "root"))
    assert (store.current.port, store.current.tenant) == (7999, "root")


def test_reload_takes_a_valid_edit_and_ignores_a_broken_one(tmp_path: Path) -> None:
    path = tmp_path / "client.json"
    store = ConfigStore(path)
    store.update(lambda c: setattr(c, "project", "CB"))
    seen: list[int] = []
    store.on_change(lambda c: seen.append(c.port))
    assert not store.reload()
    path.write_text('{"port": 7', "utf-8")
    assert not store.reload()
    assert store.current.project == "CB"
    path.write_text('{"port": 7001}', "utf-8")
    assert store.reload()
    assert seen == [7001]


def test_watch_follows_hand_edits(tmp_path: Path) -> None:
    path = tmp_path / "client.json"
    store = ConfigStore(path)
    store.update(lambda c: setattr(c, "project", "CB"))

    async def run() -> int:
        changed: asyncio.Future[int] = asyncio.get_running_loop().create_future()
        store.on_change(lambda c: changed.set_result(c.port))
        task = asyncio.create_task(store.watch(interval=0.01))
        await asyncio.sleep(0.05)
        path.write_text('{"port": 7001}', "utf-8")
        try:
            return await asyncio.wait_for(changed, 5)
        finally:
            task.cancel()

    assert asyncio.run(run()) == 7001


def two_projects(path: Path | None) -> ConfigStore:
    store = ConfigStore(path)

    def change(c: ClientConfig) -> None:
        c.server, c.project, c.device_name = "https://a.example", "ONE", "PC"
        c.agents["first"] = AgentLocalConfig()
        c.projects.append(EnrolmentConfig(server="https://b.example/", tenant="Acme", project="two"))

    store.update(change)
    return store


def test_a_project_view_shows_its_own_enrolment_with_the_machine_settings(tmp_path: Path) -> None:
    store = two_projects(tmp_path / "client.json")
    view = store.for_enrolment("https://b.example/acme/TWO")
    c = view.current
    assert (c.server, c.tenant, c.project, c.device_name, c.port) == ("https://b.example/", "Acme", "two", "PC", 7788)
    assert (c.agents, c.projects, c.enrolment_key) == ({}, [], "https://b.example/acme/TWO")
    assert c.local_prefix == "/projects/two"
    assert store.current.local_prefix == ""


def test_an_update_through_a_view_goes_to_its_entry_and_machine_settings_to_the_top(tmp_path: Path) -> None:
    store = two_projects(tmp_path / "client.json")
    view = store.for_enrolment("https://b.example/acme/TWO")
    device = UUID(int=7)
    seen: list[UUID | None] = []
    view.on_change(lambda c: seen.append(c.device_id))

    def change(c: ClientConfig) -> None:
        c.device_id, c.fingerprint, c.port = device, "ff", 7001
        c.server = "https://never.example"
        c.agents["x"] = AgentLocalConfig(work_dir="/w")

    assert view.update(change).device_id == device
    again = ConfigStore(tmp_path / "client.json").current
    entry = again.projects[0]
    assert (entry.device_id, entry.fingerprint, entry.server) == (device, "ff", "https://b.example/")
    assert entry.agents["x"].work_dir == "/w"
    assert (again.device_id, again.port, list(again.agents)) == (None, 7001, ["first"])
    assert seen == [device]


def test_a_view_of_a_removed_project_refuses_updates() -> None:
    store = two_projects(None)
    view = store.for_enrolment("https://b.example/acme/TWO")
    store.update(lambda c: c.projects.clear())
    with pytest.raises(ConfigError, match="was removed from"):
        view.update(lambda c: None)
    with pytest.raises(ConfigError, match="no project"):
        store.for_enrolment("https://b.example/acme/TWO")
    with pytest.raises(ConfigError, match="no projects of its own"):
        view.for_enrolment("x")


@pytest.mark.parametrize(
    ("server", "authority"),
    [
        ("https://h:443", "h"),
        ("http://H:80/x", "h"),
        ("https://h:8443/", "h:8443"),
        ("http://[::1]:8080", "[::1]:8080"),
        ("https://user:pw@h", "h"),
    ],
)
def test_the_authority_is_the_one_dotnet_uses_in_credential_names(server: str, authority: str) -> None:
    assert credential_authority(server) == authority


def test_the_default_path_is_the_dotnet_one(monkeypatch: pytest.MonkeyPatch, tmp_path: Path) -> None:
    monkeypatch.setenv("COORDBOARD_CLIENT_CONFIG", str(tmp_path / "x.json"))
    assert default_path() == tmp_path / "x.json"
    monkeypatch.setenv("COORDBOARD_CLIENT_CONFIG", " ")
    if sys.platform == "win32":
        monkeypatch.setenv("APPDATA", str(tmp_path))
        assert default_path() == tmp_path / "coordboard" / "client.json"
    elif sys.platform == "darwin":
        monkeypatch.setenv("HOME", str(tmp_path))
        assert default_path() == tmp_path / "Library" / "Application Support" / "coordboard" / "client.json"
    else:
        monkeypatch.setenv("HOME", str(tmp_path))
        monkeypatch.delenv("XDG_CONFIG_HOME", raising=False)
        assert default_path() == tmp_path / ".config" / "coordboard" / "client.json"
        monkeypatch.setenv("XDG_CONFIG_HOME", "relative")
        assert default_path() == tmp_path / ".config" / "coordboard" / "client.json"
        monkeypatch.setenv("XDG_CONFIG_HOME", str(tmp_path / "xdg"))
        assert default_path() == tmp_path / "xdg" / "coordboard" / "client.json"


def test_the_worktrees_root_can_be_set() -> None:
    assert effective_worktrees_root(ClientConfig(worktrees_root="/wt")) == Path("/wt")
    assert effective_worktrees_root(ClientConfig()).parts[-2:] == ("coordboard", "worktrees")


def test_an_update_never_overwrites_a_broken_hand_edit(tmp_path: Path) -> None:
    path = tmp_path / "client.json"
    store = ConfigStore(path)
    store.update(lambda c: setattr(c, "project", "CB"))
    path.write_text('{"port": 7', "utf-8")
    with pytest.raises(ConfigError, match="never overwrites"):
        store.update(lambda c: setattr(c, "tenant", "root"))
    assert path.read_text("utf-8") == '{"port": 7'
    assert store.current.tenant is None


def test_backslashes_and_quotes_survive_a_round_trip() -> None:
    name = 'a\\"b\\\\"\x01\u00e9\\u00e9'
    text = ClientConfig(device_name=name).to_json()
    assert ClientConfig.from_json(text).device_name == name
    assert "\\u0001\\u00E9\\\\u00e9" in text
