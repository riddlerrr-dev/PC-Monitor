"""Runs the dashboard and the agent's HTTPS port in one process, so there is still only one monitor loop.

    python -m app.serve        (what the Docker image runs)

`uvicorn --factory app.main:create_app` still works for the dashboard alone, without the agent port.

Two uvicorn servers share one event loop:

* the web server on PORT (HTTP, behind any proxy as before) runs the app's lifespan, and with it the monitor;
* the agent server on AGENT_PORT (HTTPS, TLS 1.2 or later) runs no lifespan.

A failed agent port never stops the hub. uvicorn calls sys.exit() when it can't open a port, so that SystemExit is
caught for the agent server only; admins see the problem and the web app and monitor carry on. Signals are handled
here, once, for both: each uvicorn server would otherwise install its own handlers and raise the signal again as
it stops, which could end the process before the other server and the monitor had shut down.
"""

from __future__ import annotations

import asyncio
import contextlib
import logging
import signal
import ssl
from collections.abc import Callable, Iterator

import uvicorn
from fastapi import FastAPI

from .agents import AgentHub

log = logging.getLogger("pcmonitor.serve")
HOST = "0.0.0.0"  # the hub is reached from the home network, as before


class Server(uvicorn.Server):
    """A uvicorn server that leaves signals to serve() below."""

    @contextlib.contextmanager
    def capture_signals(self) -> Iterator[None]:
        yield


def tls_context(_: uvicorn.Config, default: Callable[[], ssl.SSLContext]) -> ssl.SSLContext:
    context = default()
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    return context


def build(app: FastAPI, host: str = HOST) -> tuple[Server, Server | None, AgentHub]:
    """The web server, the agent server (None if the hub has no usable key) and the hub."""
    hub: AgentHub = app.state.services.agents
    config = hub.config
    web = Server(uvicorn.Config(app, host=host, port=config.port, proxy_headers=True))
    if not hub.key.ready:
        return web, None, hub  # the key's problem is already shown to admins
    agent = Server(
        uvicorn.Config(
            app.state.agent_app,
            host=host,
            port=config.agent_port,
            lifespan="off",
            proxy_headers=False,  # the address is the agent's own, for the pairing rate limit
            ssl_certfile=str(hub.key.cert_path),
            ssl_keyfile=str(hub.key.key_path),
            ssl_context_factory=tls_context,
        )
    )
    return web, agent, hub


async def run_agent(agent: Server, hub: AgentHub) -> None:
    port = hub.config.agent_port
    try:
        await agent.serve()
    except (Exception, SystemExit):  # SystemExit: uvicorn's way of saying it couldn't open the port
        log.exception("the agent port %s couldn't be opened; the dashboard and monitor carry on", port)
        hub.port_problem = (
            f"The agent port {port} couldn't be opened, so PCs can't connect to this hub. Another program may be "
            "using it (set AGENT_PORT to change it); restart the server once it's free."
        )


def stop_all(servers: list[Server]) -> None:
    """What SIGTERM and SIGINT do: ask every server to finish. The web server's lifespan then stops the monitor."""
    for s in servers:
        s.should_exit = True


async def serve(web: Server, agent: Server | None, hub: AgentHub, handle_signals: bool = True) -> None:
    servers = [s for s in (web, agent) if s is not None]

    def stop() -> None:
        stop_all(servers)

    if handle_signals:
        loop = asyncio.get_running_loop()
        for sig in (signal.SIGINT, signal.SIGTERM):
            try:
                loop.add_signal_handler(sig, stop)
            except (NotImplementedError, RuntimeError):  # Windows' event loop: fall back to a plain handler
                signal.signal(sig, lambda *_: stop())

    async def run_web() -> None:
        try:
            await web.serve()
        finally:  # however the web server ends (including failing to start), don't leave the agent port open
            if agent is not None:
                agent.should_exit = True

    await asyncio.gather(run_web(), *([run_agent(agent, hub)] if agent else []))


def main() -> None:
    from .main import create_app

    web, agent, hub = build(create_app())
    asyncio.run(serve(web, agent, hub), loop_factory=web.config.get_loop_factory())


if __name__ == "__main__":
    main()
