"""The shared sample plan: a real plan from the hub, which the Windows agent's tests read (issue #16).

The agent's tests check their plan reader against this file, and this test checks the file against what the hub sends
today, so the two sides can't drift apart. After a deliberate change to the plan, update the file with:

    UPDATE_PLAN_FIXTURE=1 uv run pytest tests/test_agent_plan_fixture.py
"""

from __future__ import annotations

import json
import os
from datetime import timedelta
from pathlib import Path
from typing import Any

from tests.conftest import Hub

FIXTURE = Path(__file__).resolve().parent.parent / "agent/tests/PCMonitor.Agent.Tests/fixtures/plan.json"


def sample_plan(hub: Hub) -> dict[str, Any]:
    """A plan with every part filled in: a dated Block, holiday mode with an end date, and a message waiting."""
    now = hub.clock.now  # Tuesday 15 December 2026, 17:00 in London
    hub.db.set_setting("block", {"active": True, "until": (now + timedelta(hours=20)).isoformat(), "by": "alex"})
    hub.db.set_setting(
        "holiday", {"enabled": True, "mode": "window", "start": "10:00", "end": "22:00", "until": "2026-12-20"}
    )
    agent_id, token = hub.pair()
    ts = int(now.timestamp())
    hub.db.queue_command(agent_id, "message", "Dinner in 10 minutes", "alex", ts, ts + 1800)
    r = hub.checkin(token)
    assert r.status_code == 200, r.text
    plan: dict[str, Any] = r.json()
    return plan


def test_the_shared_sample_plan_is_what_the_hub_sends(hub: Hub) -> None:
    plan = sample_plan(hub)
    if os.environ.get("UPDATE_PLAN_FIXTURE") == "1":
        FIXTURE.write_text(json.dumps(plan, indent=2, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")
    assert FIXTURE.exists(), f"{FIXTURE} is missing. Run: UPDATE_PLAN_FIXTURE=1 uv run pytest {Path(__file__).name}"
    saved = json.loads(FIXTURE.read_text(encoding="utf-8"))
    assert saved == plan, (
        "The agent's sample plan is out of date with the hub. If the change is deliberate, run: "
        f"UPDATE_PLAN_FIXTURE=1 uv run pytest tests/{Path(__file__).name}"
    )


def test_the_sample_plan_covers_every_part(hub: Hub) -> None:
    """The agent's tests rely on the sample having windows, a dated Block, holiday mode and a command."""
    plan = sample_plan(hub)
    assert plan["windows"] and plan["windows"][0]["start"] == "2026-12-16T13:00:00Z"  # nothing until the Block ends
    assert plan["backup"]["block"] == {"active": True, "until": "2026-12-16T13:00:00Z"}
    assert plan["backup"]["holiday"]["enabled"] is True and plan["backup"]["holiday"]["until"] == "2026-12-20"
    assert [c["text"] for c in plan["commands"]] == ["Dinner in 10 minutes"]
