"""Shared fixtures. Nothing here touches the environment or a real data folder: every test builds
its own config pointing at its own temporary folder, with an in-memory database."""

from __future__ import annotations

from dataclasses import dataclass
from datetime import datetime
from typing import Any

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient

from app.config import Config
from app.db import Database
from app.main import create_app
from app.monitor import Monitor
from app.pc import WindowsPC
from tests.fakes import TZ, Clock

H = {"X-Requested-With": "pcmonitor"}  # the dashboard's CSRF header


@pytest.fixture
def client(tmp_path):
    config = Config(data_dir=tmp_path, pc_host="192.0.2.10", pc_ssh_user="x", dry_run=True, secret_key="test")
    app = create_app(config, db=Database(":memory:"), run_monitor=False)
    with TestClient(app) as c:
        yield c


@dataclass
class Hub:
    """A hub with a fake clock: `web` is an admin signed in to the dashboard, `agent()` a client of the agent API
    (on its own port in production, so a separate app here)."""

    app: FastAPI
    db: Database
    clock: Clock
    web: TestClient

    def agent(self, address: str = "192.0.2.50", token: str | None = None) -> TestClient:
        headers = {"Authorization": f"Bearer {token}"} if token else {}
        return TestClient(self.app.state.agent_app, client=(address, 50000), headers=headers)

    def code(self) -> str:
        r = self.web.post("/api/agents/pairing-code", headers=H)
        assert r.status_code == 200, r.text
        code: str = r.json()["code"]
        return code

    def pair(self, address: str = "192.0.2.50") -> tuple[int, str]:
        r = self.agent(address).post("/agent/v1/pair", json={"code": self.code()})
        assert r.status_code == 200, r.text
        return r.json()["agent_id"], r.json()["token"]

    def checkin(self, token: str, version: str = "0.1.0", **extra: Any) -> Any:
        body = {"version": version, "clock": self.clock.now.isoformat()} | extra
        return self.agent(token=token).post("/agent/v1/checkin", json=body)

    def event_types(self) -> list[str]:
        return [e["type"] for e in self.web.get("/api/events").json()]


@pytest.fixture
def hub(tmp_path):
    clock = Clock(datetime(2026, 12, 15, 17, 0, tzinfo=TZ))  # a Tuesday, inside the default 16:00-21:00
    config = Config(data_dir=tmp_path, pc_host="192.0.2.10", pc_ssh_user="x", dry_run=True, secret_key="test")
    db = Database(":memory:")
    monitor = Monitor(config, db, WindowsPC(config), notifier=lambda *a: (True, ""), clock=clock)
    app = create_app(config, db=db, monitor=monitor, run_monitor=False)
    with TestClient(app) as web:
        r = web.post("/api/setup", json={"username": "alex", "password": "password123"}, headers=H)
        assert r.status_code == 200, r.text
        yield Hub(app, db, clock, web)
