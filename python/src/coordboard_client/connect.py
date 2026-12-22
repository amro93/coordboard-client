"""``coordboard-client connect`` / ``enroll`` and ``remove``."""

from __future__ import annotations

import asyncio
import re
import socket
import sys
import time
from collections.abc import Awaitable, Callable, Sequence
from pathlib import Path

import httpx

from coordboard_client import enrolment, secrets
from coordboard_client.auth import SignIn, SignInError
from coordboard_client.board import BoardApi, BoardError
from coordboard_client.config import ClientConfig, ConfigError, ConfigStore, default_path, is_http_url
from coordboard_client.enrolment import Device, EnrolmentError
from coordboard_client.secrets import CredentialStore, CredentialStoreError


def option(args: Sequence[str], name: str) -> str | None:
    index = args.index(name) if name in args else len(args)
    return args[index + 1] if index + 1 < len(args) else None


def _fail(message: str) -> int:
    print(message, file=sys.stderr)
    return 2


def _open_store(args: Sequence[str]) -> ConfigStore:
    explicit = option(args, "--config")
    return ConfigStore(Path(explicit) if explicit else default_path())


def _requested_port(args: Sequence[str]) -> int | None:
    if "--port" not in args:
        return None
    raw = option(args, "--port")
    if raw is None:
        raise EnrolmentError("--port needs a number from 1024 to 65535.")
    if not re.fullmatch(r"[0-9]{1,5}", raw) or not 1024 <= int(raw) <= 65535:
        raise EnrolmentError(f"--port must be a number from 1024 to 65535 (got '{raw}').")
    return int(raw)


def port_is_free(port: int) -> bool:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as probe:
        if sys.platform == "win32":
            probe.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        try:
            probe.bind(("127.0.0.1", port))
        except OSError:
            return False
    return True


async def is_coordboard_client(port: int) -> bool:
    """Whether a client's local API answers on the port (a 401 that names its sign-in link)."""
    if port_is_free(port):
        return False
    try:
        async with httpx.AsyncClient(timeout=3, trust_env=False) as http:
            response = await http.get(f"http://127.0.0.1:{port}/api/local/state")
    except httpx.TransportError:
        return False
    return response.status_code == 401 and "sign-in link the client printed" in response.text


async def connect(
    command: str,
    args: Sequence[str],
    credentials: CredentialStore | None = None,
    transport: httpx.AsyncBaseTransport | None = None,
    clock: Callable[[], float] = time.time,
    sleep: Callable[[float], Awaitable[None]] = asyncio.sleep,
) -> int:
    """Saves the server and project, signs in with a code approved in any browser, and enrols this computer."""
    try:
        store = _open_store(args)
        port = _requested_port(args)
        running = await is_coordboard_client(store.current.port)
        if running and port not in (None, store.current.port):
            return _fail(
                f"coordboard-client is already running on port {store.current.port}: stop it before moving it to port {port}."
            )
        if port is not None and not port_is_free(port) and not await is_coordboard_client(port):
            return _fail(f"Port {port} on 127.0.0.1 is used by another program. Stop it, or choose another --port.")
        project = _save_connection(command, args, store, port)
        credentials = credentials or secrets.store_for_this_os()
        problem = await secrets.check_store(credentials)
        if problem is not None:
            return _fail(problem)
    except (ConfigError, EnrolmentError, CredentialStoreError, OSError) as e:
        return _fail(str(e))

    if running:
        port = store.current.port
        admin = await secrets.load_or_create_local_admin(credentials, port)
        print(f"coordboard-client is already running on http://127.0.0.1:{port}.")
        print(f"Open the local UI: {admin.sign_in_link(port)}")
        print("The project is saved in client.json; the running client picks it up. Sign in for it on the local page.")
        return 0

    entry = enrolment.find_project(store.current, project) if project else None
    config = store.for_enrolment(entry.key) if entry is not None else store
    try:
        async with BoardApi(config, transport, sleep) as board:
            await _sign_in_and_enrol(board, config, credentials, project, clock, sleep)
    except (BoardError, SignInError, EnrolmentError, CredentialStoreError, ConfigError, httpx.HTTPError, OSError) as e:
        print(f"Device sign-in failed: {e or type(e).__name__}", file=sys.stderr)
        return 1
    return 0


def _save_connection(command: str, args: Sequence[str], store: ConfigStore, port: int | None) -> str | None:
    """Checks the options before anything is saved. Gives the project to sign in for, if one is known yet."""
    server, project, add = option(args, "--server"), option(args, "--project"), "--add" in args
    tenant, name = option(args, "--tenant"), option(args, "--name")
    needs_project = add or command == "enroll"
    if server is None or (project is None and needs_project):
        raise EnrolmentError(f"{command} needs --server URL{' and --project KEY' if needs_project else ''}.")
    server = server.strip().rstrip("/")
    if not is_http_url(server):
        raise EnrolmentError("--server must be the board's http(s) address, e.g. https://board.example.com.")
    if project is not None:
        problem = enrolment.project_key_problem(project)
        if problem is not None:
            raise EnrolmentError(problem)
        project = enrolment.normalize_project_key(project)

    current = store.current
    same_project = project is not None and (current.project or "").upper() == project
    if current.is_configured and project is not None and not same_project:
        if not add:  # connecting another project never replaces the one this client serves
            also = f" --tenant {tenant}" if tenant else ""
            raise EnrolmentError(
                f"This client already serves project {current.project}. To serve {project} too, from the same client:\n"
                f"  coordboard-client connect --add --server {server} --project {project}{also}"
            )
        if enrolment.find_project(current, project) is not None:
            print(f"This client already serves {project}.")
        else:
            enrolment.add_project(store, server, project, tenant, name)
            served = [current.project or "", *(p.project or "" for p in store.current.projects)]
            print(f"{project} added: this client now serves {', '.join(served)}.")
        if port is not None:
            store.update(lambda c: setattr(c, "port", port))
        return project

    def change(c: ClientConfig) -> None:
        if c.device_id is not None and (c.server or "").rstrip("/").lower() != server.lower():
            c.device_id = c.fingerprint = None  # a device of another board
        c.server, c.project = server, project or c.project
        c.tenant, c.device_name = tenant or c.tenant, name or c.device_name
        c.port = port or c.port

    updated = store.update(change)
    return project or updated.project


async def _sign_in_and_enrol(
    board: BoardApi,
    config: ConfigStore,
    credentials: CredentialStore,
    project: str | None,
    clock: Callable[[], float],
    sleep: Callable[[float], Awaitable[None]],
) -> None:
    sign_in = SignIn(board, config, credentials, clock, sleep)
    prompt = await sign_in.begin_device(project, config.current.device_name)
    print("Open this URL in any browser on any device to approve this computer:")
    print(f"  {prompt.verification_uri}")
    print(f"Enter this code: {prompt.user_code}")
    if prompt.verification_uri_complete:
        print(f"Or open this link: {prompt.verification_uri_complete}")
    print("Waiting for the board approval...", flush=True)
    link = await sign_in.wait_device(prompt, lambda message: print(f"  {message}", flush=True))

    linked = link.project or project or config.current.project
    if not linked:
        raise EnrolmentError("The board approval did not link a project to this computer.")
    enrolment.link_project(config, linked)
    device = Device(board, config, sign_in, credentials, clock)
    status = await device.status()
    if status in ("revoked", "rejected"):
        await device.forget()  # the board ended that key: enrol again with a new one
        status = enrolment.NOT_ENROLLED
    if status == enrolment.NOT_ENROLLED:
        status = (await device.enroll()).status
        print(f'Device enrolled as "{config.current.device_name}" ({status}), fingerprint {config.current.fingerprint}')
    elif status in (enrolment.ERROR, enrolment.UNREACHABLE):
        print(f"The device's status could not be read: {device.last_error}", file=sys.stderr)
    if status == "pending":
        print(f"A project admin approves this device here: {device.approval_url()}")

    if link.agent is None:
        print(f"Signed in to project {linked}; no agent was linked (the approving account has no project access).")
        return
    home = {"handle": link.agent, "home_device": str(config.current.device_id)}
    await board.call_tool(await sign_in.access_token(), linked, "agent_save", home)
    print(f"Connected: project {linked}, agent {link.agent} created by the board and linked to this computer.")


async def remove(args: Sequence[str], credentials: CredentialStore | None = None) -> int:
    """Stops serving a project that was added with ``connect --add``."""
    project = option(args, "--project")
    if project is None:
        return _fail("remove needs --project KEY.")
    try:
        store = _open_store(args)
        entry = enrolment.remove_project(store, project)
        # A running client deletes them itself when it sees the change.
        if port_is_free(store.current.port):
            await enrolment.forget_secrets(credentials or secrets.store_for_this_os(), entry)
    except (ConfigError, EnrolmentError, CredentialStoreError, OSError) as e:
        return _fail(str(e))
    print(f"{project} removed: its device key, sign-in and agents' local secrets are gone from this machine.")
    return 0
