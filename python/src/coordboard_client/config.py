"""``client.json``: where the board is, which project and device this client is, and how each agent app is started.

The file is shared with the .NET client (``Config/ClientConfig.cs`` and ``Config/ConfigStore.cs``): same location, names,
defaults and layout, so both clients can run side by side on one file. It never holds secrets (those are in the OS
credential store, see :mod:`coordboard_client.secrets`).

One difference: keys this client does not know are kept when it saves, so a newer client's settings are not lost.
"""

from __future__ import annotations

import asyncio
import contextlib
import copy
import dataclasses
import json
import os
import re
import sys
import tempfile
import threading
import time
import types
import typing
from collections.abc import Callable
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Self
from urllib.parse import quote, urlsplit
from uuid import UUID

CONFIG_ENV = "COORDBOARD_CLIENT_CONFIG"
ATTACHED_SESSION_APP = "attached-session"

_GUID = re.compile(r"[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}")
_INTEGER = re.compile(r"-?[0-9]+")


class ConfigError(Exception):
    """client.json can't be used as it is."""


# --- JSON, as System.Text.Json reads and writes it -------------------------------------------------------------------


def _camel(name: str) -> str:
    head, *rest = name.split("_")
    return head + "".join(part.capitalize() for part in rest)


_known_fields: dict[type[JsonModel], dict[str, tuple[str, Any]]] = {}


def _fields(model: type[JsonModel]) -> dict[str, tuple[str, Any]]:
    """The JSON name of each saved field, with its attribute and type, in file order."""
    if model not in _known_fields:
        hints = typing.get_type_hints(model)
        saved = (f for f in dataclasses.fields(model) if f.metadata.get("saved", True))
        _known_fields[model] = {_camel(f.name): (f.name, hints[f.name]) for f in saved}
    return _known_fields[model]


def _read(kind: Any, value: Any, where: str) -> Any:
    origin, args = typing.get_origin(kind), typing.get_args(kind)
    if origin is types.UnionType:
        return None if value is None else _read(args[0], value, where)
    if origin is list and isinstance(value, list):
        return [_read(args[0], item, where) for item in value]
    if origin is dict and isinstance(value, dict):
        return {name: _read(args[1], item, f"{where}.{name}") for name, item in value.items()}
    if kind is str and isinstance(value, str):
        return value
    if kind is bool and isinstance(value, bool):
        return value
    if kind is int and not isinstance(value, bool):
        number = int(value) if isinstance(value, str) and _INTEGER.fullmatch(value) else value
        if isinstance(number, int) and -(2**31) <= number < 2**31:
            return number
    if kind is UUID and isinstance(value, str) and _GUID.fullmatch(value):
        return UUID(value)
    if isinstance(kind, type) and issubclass(kind, JsonModel) and isinstance(value, dict):
        return kind.from_object(value, where)
    raise ConfigError(f"{where} has a value of the wrong type")


def _write(value: Any) -> Any:
    if isinstance(value, JsonModel):
        return value.to_object()
    if isinstance(value, list):
        return [_write(item) for item in value]
    if isinstance(value, dict):
        return {name: _write(item) for name, item in value.items()}
    return str(value) if isinstance(value, UUID) else value


# Each escape json.dumps wrote, and each character System.Text.Json escapes and json.dumps does not.
_ESCAPED = re.compile(r"\\u[0-9a-f]{4}|\\.|[&'+<>`\x7f-\U0010ffff]")


def _escape(match: re.Match[str]) -> str:
    found = match[0]
    if found.startswith("\\u"):
        return "\\u" + found[2:].upper()
    if found == '\\"':
        return "\\u0022"
    if found.startswith("\\"):
        return found
    units = found.encode("utf-16-be", "surrogatepass")
    return "".join(f"\\u{units[i]:02X}{units[i + 1]:02X}" for i in range(0, len(units), 2))


def _dump(value: Any, newline: str) -> str:
    """Indented JSON with the default escaping of System.Text.Json."""
    text = json.dumps(value, indent=2, ensure_ascii=False, allow_nan=False)
    return _ESCAPED.sub(_escape, text).replace("\n", newline)


@dataclass
class JsonModel:
    """One object of client.json."""

    # Keys of a newer client: kept as they are.
    extra: dict[str, Any] = field(default_factory=dict, kw_only=True, metadata={"saved": False})

    @classmethod
    def from_object(cls, data: dict[str, Any], where: str = "client.json") -> Self:
        known = {name.lower(): (name, *spec) for name, spec in _fields(cls).items()}
        values: dict[str, Any] = {}
        extra: dict[str, Any] = {}
        for name, value in data.items():
            if name.lower() in known:
                json_name, attribute, kind = known[name.lower()]
                if value is None and typing.get_origin(kind) in (list, dict):
                    values.pop(attribute, None)  # null for a collection: an empty one
                else:
                    values[attribute] = _read(kind, value, f"{where}: {json_name}")
            elif name.lower() not in cls.computed_names():
                extra[name] = value
        return cls(**values, extra=extra)

    def to_object(self) -> dict[str, Any]:
        saved = {name: _write(getattr(self, attribute)) for name, (attribute, _) in _fields(type(self)).items()}
        return {name: value for name, value in saved.items() if value is not None} | self.computed() | self.extra

    def computed(self) -> dict[str, Any]:
        """Values that are written for a reader and ignored on load."""
        return {}

    @classmethod
    def computed_names(cls) -> frozenset[str]:
        return frozenset()


# --- The models ------------------------------------------------------------------------------------------------------


@dataclass
class AdapterConfig(JsonModel):
    """How to start one agent app. Placeholders: {sessionId} {prompt} {model} {handle} {project} {mcpUrl} {workDir}."""

    command: str = ""
    fresh_args: list[str] = field(default_factory=list)
    resume_args: list[str] = field(default_factory=list)
    model_args: list[str] = field(default_factory=list)
    read_only_args: list[str] = field(default_factory=list)
    prompt_via: str = "stdin"
    parser: str = "text"
    resume_after_stop: bool | None = None
    can_compact: bool | None = None
    context_limit_tokens: int | None = None
    limit_detection: str = "auto"
    limit_patterns: list[str] = field(default_factory=list)
    session_logs: list[str] = field(default_factory=list)
    env: dict[str, str] = field(default_factory=dict)


@dataclass
class AgentCliPath(JsonModel):
    path: str | None = None


@dataclass
class AgentLocalConfig(JsonModel):
    """This machine's settings of one agent."""

    work_dir: str | None = None
    app: str | None = None
    auto_claim: bool = False
    supervised: bool = False
    attached_only: bool = False
    allow_restart: bool = False
    restart_hand_attached: bool = True
    kilo_session_port: int | None = None
    kilo_auto_approve: bool = True
    acp: str | None = None
    acp_env: dict[str, str] | None = None
    acp_mode: str | None = None

    @property
    def is_attached_only(self) -> bool:
        """The client must never start or claim for this agent itself."""
        return (
            self.attached_only or self.kilo_session_port is not None or (self.app or "").lower() == ATTACHED_SESSION_APP
        )

    def computed(self) -> dict[str, Any]:
        return {"isAttachedOnly": self.is_attached_only}

    @classmethod
    def computed_names(cls) -> frozenset[str]:
        return frozenset({"isattachedonly"})


@dataclass
class MergeWorkerConfig(JsonModel):
    """One project's client merge worker; its credential is in the OS store, never here."""

    enabled: bool = False
    work_dir: str | None = None
    credential_handle: str | None = None
    poll_seconds: int = 30


@dataclass
class EnrolmentConfig(JsonModel):
    """One more project this client serves (the first one is the top level of client.json)."""

    server: str | None = None
    tenant: str | None = None
    project: str | None = None
    device_id: UUID | None = None
    device_name: str | None = None
    fingerprint: str | None = None
    agents: dict[str, AgentLocalConfig] = field(default_factory=dict)

    @property
    def key(self) -> str:
        """``server/tenant/project``: names the enrolment's credentials."""
        tenant = "-" if self.tenant is None else self.tenant.lower()
        return f"{(self.server or '').rstrip('/').lower()}/{tenant}/{(self.project or '').upper()}"


@dataclass
class ClientConfig(JsonModel):
    server: str | None = None
    tenant: str | None = None
    project: str | None = None
    device_id: UUID | None = None
    device_name: str | None = None
    fingerprint: str | None = None
    port: int = 7788
    board_web_url: str | None = None
    context_limit_tokens: int = 150_000
    max_run_minutes: int = 60
    idle_timeout_seconds: int = 1200
    batch_size: int = 5
    adapters: dict[str, AdapterConfig] = field(default_factory=dict)
    agents: dict[str, AgentLocalConfig] = field(default_factory=dict)
    agent_work_roots: list[str] = field(default_factory=list)
    allowed_run_flags: list[str] = field(default_factory=list)
    agent_clis: dict[str, AgentCliPath] = field(default_factory=dict)
    run_slots: dict[str, int] = field(default_factory=dict)
    max_concurrent_tasks: int = 0
    worktrees_root: str | None = None
    heartbeat_every_minutes: int = 4
    max_heartbeat_failures: int = 2
    kilo_auto_start_minutes: int = 0
    merge_worker: MergeWorkerConfig = field(default_factory=MergeWorkerConfig)
    projects: list[EnrolmentConfig] = field(default_factory=list)

    enrolment_key: str | None = field(default=None, metadata={"saved": False})
    """None for the first project; another project's :attr:`EnrolmentConfig.key` in its view. Never saved."""

    @classmethod
    def from_json(cls, text: str) -> ClientConfig:
        def refuse(constant: str) -> None:
            raise ConfigError(f"{constant} is not JSON")

        try:
            data = json.loads(text, parse_constant=refuse)
        except (ValueError, RecursionError) as e:
            raise ConfigError(str(e)) from e
        if not isinstance(data, dict):
            raise ConfigError("client.json is not an object")
        return cls.from_object(data)

    def to_json(self, newline: str = os.linesep) -> str:
        return _dump(self.to_object(), newline)

    @property
    def is_configured(self) -> bool:
        return bool((self.server or "").strip() and (self.project or "").strip())

    @property
    def server_url(self) -> str | None:
        """The board's address without a trailing slash, or None when it is not an absolute http(s) address."""
        url = (self.server or "").strip().rstrip("/")
        return url if is_http_url(url) else None

    @property
    def local_prefix(self) -> str:
        """The project's path on the local client: "" for the first project, "/projects/{key}" for another one."""
        return "" if self.enrolment_key is None else "/projects/" + quote(self.project or "", safe="")


def is_http_url(value: str) -> bool:
    try:
        parts = urlsplit(value)
        return parts.scheme in ("http", "https") and bool(parts.hostname) and (parts.port is None or parts.port > 0)
    except ValueError:
        return False


def credential_authority(server: str) -> str:
    """Host, and the port when it is not the scheme's own: .NET's ``Uri.Authority``, part of the credential names."""
    parts = urlsplit(server.strip())
    host = parts.hostname or ""
    if ":" in host:
        host = f"[{host}]"
    default = {"http": 80, "https": 443}.get(parts.scheme)
    return host if parts.port in (None, default) else f"{host}:{parts.port}"


# --- Folders ---------------------------------------------------------------------------------------------------------


def _user_folder(windows: str, xdg: str, xdg_default: str) -> Path:
    if sys.platform == "win32":
        root = os.environ.get(windows, "").strip()
        return Path(root) if root else Path.home() / "AppData" / ("Roaming" if windows == "APPDATA" else "Local")
    if sys.platform == "darwin":
        return Path.home() / "Library" / "Application Support"
    root = os.environ.get(xdg, "")
    return Path(root) if root.startswith("/") else Path.home() / xdg_default


def default_path() -> Path:
    explicit = os.environ.get(CONFIG_ENV, "")
    if explicit.strip():
        return Path(explicit)
    return _user_folder("APPDATA", "XDG_CONFIG_HOME", ".config") / "coordboard" / "client.json"


def effective_worktrees_root(config: ClientConfig) -> Path:
    if (config.worktrees_root or "").strip():
        return Path(typing.cast(str, config.worktrees_root))
    return _user_folder("LOCALAPPDATA", "XDG_DATA_HOME", ".local/share") / "coordboard" / "worktrees"


# --- The store -------------------------------------------------------------------------------------------------------


class ConfigStore:
    """Loads and saves client.json and holds the live copy.

    Readers take :attr:`current` and don't change it; writers go through :meth:`update`. A hand edit of the file is
    picked up while the client runs, and a save never writes an older copy over it. Safe to use from several threads.
    """

    def __init__(self, path: Path | None, initial: ClientConfig | None = None) -> None:
        self.path = path
        self.enrolment_key: str | None = None
        self._machine: ConfigStore | None = None
        self._gate = threading.RLock()
        self._listeners: list[Callable[[ClientConfig], None]] = []
        self._last_text: str | None = None
        if initial is not None:
            self._current = initial
            return
        try:
            self._last_text = _read_text(path)
            blank = not (self._last_text or "").strip()
            self._current = ClientConfig() if blank else ClientConfig.from_json(self._last_text or "")
        except (ConfigError, UnicodeError) as e:
            raise ConfigError(
                f"{path} is not valid JSON: fix or remove it (the client never overwrites it). {e}"
            ) from e

    @property
    def current(self) -> ClientConfig:
        with self._gate:
            return self._current

    def on_change(self, listener: Callable[[ClientConfig], None]) -> None:
        """Calls ``listener`` with the new config after each change, on the thread that made or saw it."""
        self._listeners.append(listener)

    def update(self, change: Callable[[ClientConfig], None]) -> ClientConfig:
        """Applies ``change`` to a copy and saves it; when it raises, nothing changes."""
        if self._machine is not None:
            key = typing.cast(str, self.enrolment_key)

            def through_view(machine: ClientConfig) -> None:
                view = _view(machine, key)
                if view is None:
                    raise ConfigError(f"project {key} was removed from client.json")
                change(view)
                _write_back(machine, view, key)

            return typing.cast(ClientConfig, _view(self._machine.update(through_view), key))

        with self._gate:
            self._take_hand_edit()
            following = copy.deepcopy(self._current)
            change(following)
            self._save(following)
            self._current = following
        self._notify(following)
        return following

    def reload(self) -> bool:
        """Reads the file again: a changed, valid file becomes the live copy."""
        if self._machine is not None:
            return self._machine.reload()
        with self._gate:
            following = self._sync_from_disk(_read_text(self.path))
        if following is None:
            return False
        self._notify(following)
        return True

    async def watch(self, interval: float = 1.0) -> None:
        """Follows hand edits of the file until cancelled."""
        if self._machine is not None:
            await self._machine.watch(interval)
            return
        seen: tuple[int, int] | None = None
        while self.path is not None:
            stamp = None
            with contextlib.suppress(OSError):
                stat = self.path.stat()
                stamp = (stat.st_mtime_ns, stat.st_size)
            if stamp != seen:
                with contextlib.suppress(OSError, UnicodeError):  # still being written: tried again next round
                    self.reload()
                    seen = stamp
            await asyncio.sleep(interval)

    def for_enrolment(self, key: str) -> ConfigStore:
        """The config as one more project sees it: its own server, tenant, project, device and agents, with the machine
        settings of the top level. Updates go back into that entry, in the same file."""
        if self._machine is not None:
            raise ConfigError("a project view has no projects of its own")
        first = _view(self.current, key)
        if first is None:
            raise ConfigError(f"no project {key} in client.json")
        store = ConfigStore(self.path, first)
        store._machine = self
        store.enrolment_key = key

        def follow(machine: ClientConfig) -> None:
            view = _view(machine, key)
            if view is not None:
                with store._gate:
                    store._current = view
                store._notify(view)

        self.on_change(follow)
        return store

    def _notify(self, config: ClientConfig) -> None:
        for listener in list(self._listeners):
            listener(config)

    def _take_hand_edit(self) -> None:
        """Before a save: an edit not seen yet is kept, and a broken one is refused, not overwritten."""
        for attempt in range(5):
            text = _read_text(self.path)
            self._sync_from_disk(text)
            if text is None or not text.strip() or text == self._last_text:
                return
            if attempt < 4:
                time.sleep(0.05)  # an editor may still be writing it
        raise ConfigError(f"{self.path} is not valid JSON: fix it, then try again (the client never overwrites it).")

    def _sync_from_disk(self, text: str | None) -> ClientConfig | None:
        if text is None or text == self._last_text or not text.strip():
            return None
        try:
            parsed = ClientConfig.from_json(text)
        except ConfigError:
            return None  # a half-written or broken edit: keep the live copy until the file is valid
        self._last_text = text
        self._current = parsed
        return parsed

    def _save(self, config: ClientConfig) -> None:
        if self.path is None:
            return
        text = config.to_json()
        self.path.parent.mkdir(parents=True, exist_ok=True)
        handle, name = tempfile.mkstemp(prefix=self.path.name + ".", suffix=".tmp", dir=self.path.parent)
        temporary = Path(name)
        try:
            with os.fdopen(handle, "wb") as file:
                file.write(text.encode())
            _with_retries(lambda: os.replace(temporary, typing.cast(Path, self.path)))
        except BaseException:
            temporary.unlink(missing_ok=True)
            raise
        self._last_text = text


def _view(machine: ClientConfig, key: str) -> ClientConfig | None:
    entry = next((p for p in machine.projects if p.key == key), None)
    if entry is None:
        return None
    entry = copy.deepcopy(entry)
    view = copy.deepcopy(machine)
    view.server, view.tenant, view.project = entry.server, entry.tenant, entry.project
    view.device_id, view.fingerprint, view.agents = entry.device_id, entry.fingerprint, entry.agents
    view.device_name = entry.device_name if entry.device_name is not None else machine.device_name
    view.projects = []
    view.enrolment_key = key
    return view


def _write_back(machine: ClientConfig, view: ClientConfig, key: str) -> None:
    # Server, tenant and project name the enrolment and never change through a view.
    entry = next(p for p in machine.projects if p.key == key)
    entry.device_id, entry.device_name = view.device_id, view.device_name
    entry.fingerprint, entry.agents = view.fingerprint, view.agents
    # Machine settings changed through a project view are the machine's.
    machine.port = view.port
    machine.context_limit_tokens = view.context_limit_tokens
    machine.max_run_minutes = view.max_run_minutes
    machine.batch_size = view.batch_size
    machine.adapters = view.adapters
    machine.run_slots = view.run_slots


def _with_retries[T](action: Callable[[], T]) -> T:
    """Another program (an editor, the .NET client) may hold the file for a moment."""
    for _ in range(5):
        try:
            return action()
        except FileNotFoundError:
            raise
        except OSError:
            time.sleep(0.05)
    return action()


def _read_text(path: Path | None) -> str | None:
    if path is None:
        return None
    try:
        data = _with_retries(path.read_bytes)
    except FileNotFoundError:
        return None
    if data.startswith((b"\xff\xfe", b"\xfe\xff")):
        return data.decode("utf-16")
    return data.decode("utf-8-sig")
