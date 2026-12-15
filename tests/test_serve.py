"""The two servers in one process (app/serve.py), on real sockets, with the test client in scripts/agent_client.py."""

from __future__ import annotations

import asyncio
import http.client
import http.cookiejar
import json
import os
import signal
import socket
import ssl
import subprocess
import sys
import threading
import time
import urllib.request
from collections.abc import Callable, Iterator
from datetime import datetime
from pathlib import Path
from typing import Any

import pytest

from app import serve
from app.main import create_app
from app.monitor import Monitor
from scripts.agent_client import AgentClient, HubError, PinMismatchError
from tests.conftest import H
from tests.fakes import TZ, World

ROOT = Path(__file__).resolve().parent.parent
LOCAL = "127.0.0.1"


def wait_for(condition: Callable[[], object], timeout: float = 15.0) -> None:
    end = time.monotonic() + timeout
    while not condition():
        if time.monotonic() > end:
            raise AssertionError("timed out")
        time.sleep(0.05)


def free_port() -> int:
    with socket.socket() as s:
        s.bind((LOCAL, 0))
        return int(s.getsockname()[1])


def port_of(server: serve.Server) -> int:
    return int(server.servers[0].sockets[0].getsockname()[1])


class Running:
    """app/serve.py's servers on a thread with their own event loop."""

    def __init__(self, world: World, run_monitor: bool = False) -> None:
        self.monitor = Monitor(world.config, world.db, world.pc, notifier=lambda *a: (True, ""))  # the real clock
        app = create_app(world.config, db=world.db, pc=world.pc, monitor=self.monitor, run_monitor=run_monitor)
        self.web, self.agent, self.hub = serve.build(app, host=LOCAL)
        self.left_running: list[asyncio.Task[Any]] | None = None
        self.loop: asyncio.AbstractEventLoop | None = None
        self.thread = threading.Thread(target=lambda: asyncio.run(self._main()), daemon=True)
        self.thread.start()
        wait_for(lambda: self.web.started and (self.agent is None or self.agent.started or self.hub.port_problem))

    async def _main(self) -> None:
        self.loop = asyncio.get_running_loop()
        await serve.serve(self.web, self.agent, self.hub, handle_signals=False)
        self.left_running = [t for t in asyncio.all_tasks() if t is not asyncio.current_task()]

    @property
    def web_url(self) -> str:
        return f"http://{LOCAL}:{port_of(self.web)}"

    @property
    def agent_url(self) -> str:
        assert self.agent is not None
        return f"https://{LOCAL}:{port_of(self.agent)}"

    def stop(self) -> None:
        """As SIGTERM does: the handler runs on the event loop."""
        assert self.loop is not None
        servers = [s for s in (self.web, self.agent) if s is not None]
        self.loop.call_soon_threadsafe(serve.stop_all, servers)
        self.thread.join(15)
        assert not self.thread.is_alive(), "the servers didn't stop"


@pytest.fixture
def world(tmp_path: Path) -> World:
    return World(datetime.now(TZ), data_dir=tmp_path, port=0, agent_port=0, poll_seconds=1, dry_run=True)


@pytest.fixture
def running(world: World) -> Iterator[Running]:
    r = Running(world)
    yield r
    if r.thread.is_alive():
        r.stop()


def admin(base: str) -> urllib.request.OpenerDirector:
    """A signed-in dashboard session over plain HTTP, like a browser."""
    opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
    body = json.dumps({"username": "alex", "password": "password123"}).encode()
    req = urllib.request.Request(base + "/api/setup", body, {"Content-Type": "application/json", **H})
    opener.open(req, timeout=10).read()
    return opener


def get_json(url: str) -> tuple[int, Any]:
    try:
        with urllib.request.urlopen(url, timeout=10) as r:
            return r.status, json.loads(r.read())
    except urllib.error.HTTPError as e:
        return e.code, json.loads(e.read())


def test_https_on_the_agent_port_with_the_pinned_key(running: Running) -> None:
    assert running.agent is not None and running.agent.config.ssl is not None
    assert running.agent.config.ssl.minimum_version == ssl.TLSVersion.TLSv1_2
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    context.check_hostname, context.verify_mode = False, ssl.CERT_NONE
    with (
        socket.create_connection((LOCAL, port_of(running.agent)), timeout=10) as raw,
        context.wrap_socket(raw) as tls,
    ):
        assert tls.version() in ("TLSv1.2", "TLSv1.3")
        der = tls.getpeercert(binary_form=True)
    from scripts.agent_client import spki_sha256

    assert der and spki_sha256(der) == running.hub.key.fingerprint


def test_the_test_client_pairs_checks_in_reports_and_is_refused_after_unpairing(
    running: Running, tmp_path: Path
) -> None:
    web = admin(running.web_url)
    code = json.loads(web.open(urllib.request.Request(running.web_url + "/api/agents/pairing-code", b"", H)).read())
    client = AgentClient(tmp_path / "agent-client.json", running.agent_url)
    agent_id = client.pair(code["code"])
    assert client.state["pin"] == running.hub.key.fingerprint
    plan = client.checkin("0.1.0")
    assert plan["horizon"] and "windows" in plan
    assert client.event("power_on", "PC turned on") == "stored"
    overview = json.loads(web.open(running.web_url + "/api/agents").read())
    assert overview["pc"]["version"] == "0.1.0" and overview["pc"]["last_checkin"]
    web.open(urllib.request.Request(f"{running.web_url}/api/agents/{agent_id}", None, H, method="DELETE")).read()
    with pytest.raises(HubError) as refused:
        client.checkin()
    assert refused.value.status == 401


def test_the_client_checks_the_pin_before_sending_anything(running: Running, tmp_path: Path) -> None:
    code = running.hub.new_code().value
    state = tmp_path / "agent-client.json"
    state.write_text(json.dumps({"hub": running.agent_url, "pin": "00" * 32}))  # paired with some other hub
    client = AgentClient(state, running.agent_url)
    with pytest.raises(PinMismatchError):
        client.pair(code)
    assert running.hub.codes.current() is not None  # the code was never sent, so it's still unused
    assert not running.hub.db.paired_agents()


def test_the_client_gives_up_on_a_silent_hub(tmp_path: Path) -> None:
    with socket.socket() as silent:  # accepts the connection, never answers the handshake
        silent.bind((LOCAL, 0))
        silent.listen()
        url = f"https://{LOCAL}:{silent.getsockname()[1]}"
        client = AgentClient(tmp_path / "s.json", url, timeout=0.5)
        started = time.monotonic()
        with pytest.raises(TimeoutError):
            client.pair("123456")
        assert time.monotonic() - started < 5


def test_the_http_port_refuses_agent_routes(running: Running) -> None:
    status, body = get_json(running.web_url + "/agent/v1/checkin")
    assert status == 404 and "HTTPS agent port" in body["detail"]
    assert running.agent is not None
    plain = http.client.HTTPConnection(LOCAL, port_of(running.agent), timeout=5)  # plain HTTP to the TLS port
    try:
        plain.request("POST", "/agent/v1/checkin", "{}")
        assert plain.getresponse().status != 200
    except (OSError, http.client.HTTPException):
        pass  # the TLS server drops a plain HTTP request
    finally:
        plain.close()


def test_a_busy_agent_port_never_stops_the_hub(tmp_path: Path) -> None:
    with socket.socket() as squatter:
        squatter.bind((LOCAL, 0))
        squatter.listen()
        busy = squatter.getsockname()[1]
        world = World(datetime.now(TZ), data_dir=tmp_path, port=0, agent_port=busy, poll_seconds=1, dry_run=True)
        r = Running(world, run_monitor=True)
        try:
            wait_for(lambda: r.hub.port_problem)
            assert f"agent port {busy}" in (r.hub.port_problem or "")
            assert get_json(r.web_url + "/api/health") == (200, {"ok": True})
            first = r.monitor.last_check
            wait_for(lambda: r.monitor.last_check > first + 1)  # the monitor keeps checking
            assert get_json(r.web_url + "/api/health")[0] == 200
            assert r.thread.is_alive()
        finally:
            r.stop()


def test_stopping_ends_both_servers_and_the_monitor(world: World) -> None:
    r = Running(world, run_monitor=True)
    web_url, agent_port = r.web_url, port_of(r.agent) if r.agent else None
    first = r.monitor.last_check
    wait_for(lambda: r.monitor.last_check > first)
    r.stop()
    assert r.left_running == []  # the monitor's tasks finished, nothing left behind
    with pytest.raises(OSError):
        urllib.request.urlopen(web_url + "/api/health", timeout=2)
    assert agent_port is not None
    with pytest.raises(OSError):
        socket.create_connection((LOCAL, agent_port), timeout=2)


@pytest.mark.skipif(os.name != "posix", reason="SIGTERM is POSIX; CI runs this on Linux")
def test_one_sigterm_stops_everything_cleanly(tmp_path: Path) -> None:
    web, agent = free_port(), free_port()
    env = {
        "PATH": os.environ.get("PATH", ""),
        "HOME": str(tmp_path),
        "DATA_DIR": str(tmp_path / "data"),
        "PORT": str(web),
        "AGENT_PORT": str(agent),
        "DRY_RUN": "true",
        "CHECK_ARP": "false",
        "SECRET_KEY": "test",
        "TZ": "Europe/London",
        "PYTHONUNBUFFERED": "1",
    }
    proc = subprocess.Popen(
        [sys.executable, "-m", "app.serve"], cwd=ROOT, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT
    )
    try:

        def healthy() -> bool:
            try:
                return get_json(f"http://{LOCAL}:{web}/api/health")[0] == 200
            except OSError:
                return proc.poll() is not None  # stop waiting if it died

        wait_for(healthy, 30)
        assert proc.poll() is None
        with socket.create_connection((LOCAL, agent), timeout=5):
            pass  # the agent port is open too
        proc.send_signal(signal.SIGTERM)
        out, _ = proc.communicate(timeout=10)
    finally:
        if proc.poll() is None:
            proc.kill()
            proc.communicate()
    log = out.decode(errors="replace")
    assert proc.returncode == 0, log
    assert "Application shutdown complete" in log
    assert log.count("Finished server process") == 2, log
