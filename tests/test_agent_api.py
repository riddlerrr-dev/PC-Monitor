"""The API a paired agent uses: check-in and the plan, events, and command acknowledgements."""

from __future__ import annotations

import json
from collections.abc import Iterator
from datetime import UTC, datetime, timedelta
from typing import Any

from app import agents, db, policy
from tests.conftest import H, Hub

PLAN_KEYS = {
    "hub_time",
    "horizon",
    "windows",
    "warnings",
    "grace_seconds",
    "enforcement_enabled",
    "backup",
    "commands",
}
BACKUP_KEYS = {"time_zone", "schedule", "holiday", "block"}
RULE_KEYS = {"mode", "start", "end"}


def event(
    id_: str, type_: str = "power_on", at: datetime | None = None, message: str = "PC turned on"
) -> dict[str, Any]:
    return {"id": id_, "type": type_, "time": (at or datetime.now(UTC)).isoformat(), "message": message}


def send(hub: Hub, token: str, *events: dict[str, Any]) -> Any:
    r = hub.agent(token=token).post("/agent/v1/events", json={"events": list(events)})
    assert r.status_code == 200, r.text
    return {x["id"]: x["status"] for x in r.json()["results"]}


def stored(hub: Hub) -> list[dict[str, Any]]:
    return [e for e in hub.web.get("/api/events").json() if e["type"] in agents.AGENT_EVENT_TYPES]


# ---------- check-in ----------


def test_checkin_records_version_time_and_clock(hub: Hub) -> None:
    agent_id, token = hub.pair()
    pc_clock = hub.clock.now - timedelta(minutes=3)  # the PC's clock is a little slow
    r = hub.checkin(token, version="0.1.0-beta+7", clock=pc_clock.isoformat())
    assert r.status_code == 200, r.text
    row = hub.db.get_agent(agent_id)
    assert row["version"] == "0.1.0-beta+7"
    assert row["last_checkin"] == int(hub.clock.now.timestamp())
    assert row["agent_clock"] == int(pc_clock.timestamp())
    pc = hub.web.get("/api/agents").json()["pc"]
    assert pc["version"] == "0.1.0-beta+7" and pc["last_checkin"] == row["last_checkin"]


def test_checkin_refuses_a_bad_version_without_echoing_it(hub: Hub) -> None:
    _, token = hub.pair()
    for bad in ("", "1.0 <script>", "x" * 33, "1.0\n2"):
        r = hub.checkin(token, version=bad)
        assert r.status_code == 422
        assert bad not in r.text or not bad
    assert hub.checkin(token, clock="2026-12-15T17:00:00").status_code == 422  # a time without a zone


def test_the_plan_has_only_the_listed_fields(hub: Hub) -> None:
    """Built field by field: no ntfy address or token, no user names, nothing else from the settings."""
    hub.db.set_setting("notify", {"ntfy_url": "https://ntfy.sh/secret-topic", "ntfy_token": "tk_secret", "events": []})
    until = hub.clock.now + timedelta(days=2)
    hub.db.set_setting("block", {"active": True, "until": until.isoformat(), "by": "alex"})
    hub.db.set_setting("extension", {"from": None, "until": None, "by": "alex"})
    _, token = hub.pair()
    now = int(hub.clock.now.timestamp())
    hub.db.queue_command(1, "message", "Dinner", "alex", now, now + 1800)
    plan = hub.checkin(token).json()
    assert set(plan) == PLAN_KEYS
    assert set(plan["backup"]) == BACKUP_KEYS
    assert set(plan["backup"]["schedule"]) == {"mon", "tue", "wed", "thu", "fri", "sat", "sun"}
    assert all(set(r) == RULE_KEYS for r in plan["backup"]["schedule"].values())
    assert set(plan["backup"]["holiday"]) == RULE_KEYS | {"enabled", "until"}
    assert set(plan["backup"]["block"]) == {"active", "until"}
    assert all(set(w) == {"start", "end"} for w in plan["windows"])
    assert [set(c) for c in plan["commands"]] == [{"id", "type", "text", "expires_at"}]
    text = json.dumps(plan)
    for leaked in ("ntfy", "secret", "tk_", "alex", '"by"'):
        assert leaked not in text


def test_the_plan_matches_the_policy(hub: Hub) -> None:
    hub.db.set_setting(
        "extension", {"from": hub.clock.now.isoformat(), "until": hub.clock.now.replace(hour=22).isoformat()}
    )
    _, token = hub.pair()
    plan = hub.checkin(token).json()
    windows, horizon = policy.allowed_windows(hub.clock.now, hub.db.get_settings(), hub.clock.now.tzinfo)  # type: ignore[arg-type]
    assert plan["hub_time"] == "2026-12-15T17:00:00Z"
    assert plan["horizon"] == agents.iso(horizon) == "2027-01-12T17:00:00Z"
    assert plan["windows"] == [{"start": agents.iso(s), "end": agents.iso(e)} for s, e in windows]
    assert plan["windows"][0] == {"start": "2026-12-15T16:00:00Z", "end": "2026-12-15T22:00:00Z"}  # extra time added
    assert plan["warnings"] == [15, 5, 1] and plan["grace_seconds"] == 60 and plan["enforcement_enabled"] is True
    assert plan["backup"]["time_zone"] == "Europe/London"
    assert plan["backup"]["block"] == {"active": False, "until": None}


def test_a_dated_and_an_open_ended_block_in_the_plan(hub: Hub) -> None:
    _, token = hub.pair()
    until = hub.clock.now + timedelta(days=1)
    hub.db.set_setting("block", {"active": True, "until": until.isoformat(), "by": "alex"})
    plan = hub.checkin(token).json()
    assert plan["backup"]["block"] == {"active": True, "until": "2026-12-16T17:00:00Z"}
    assert plan["windows"][0]["start"] == "2026-12-16T17:00:00Z"  # nothing before the Block ends
    hub.db.set_setting("block", {"active": True, "until": None, "by": "alex"})
    plan = hub.checkin(token).json()
    assert plan["backup"]["block"] == {"active": True, "until": None} and plan["windows"] == []


def test_holiday_all_day_with_no_end_reaches_the_horizon(hub: Hub) -> None:
    _, token = hub.pair()
    hub.db.set_setting("holiday", {"enabled": True, "mode": "all", "start": "00:00", "end": "00:00", "until": None})
    plan = hub.checkin(token).json()
    assert plan["windows"][-1]["end"] == plan["horizon"]
    assert plan["backup"]["holiday"] == {
        "enabled": True,
        "mode": "all",
        "start": "00:00",
        "end": "00:00",
        "until": None,
    }


# ---------- events ----------


def test_a_late_event_keeps_its_original_time(hub: Hub) -> None:
    _, token = hub.pair()
    hub.clock.advance(hours=3)
    happened = hub.clock.now - timedelta(hours=2)  # while the hub couldn't be reached
    assert send(hub, token, event("e1", "shutdown_sent", happened, "Shutdown sent, outside allowed hours")) == {
        "e1": "stored"
    }
    (e,) = stored(hub)
    assert e["ts"] == int(happened.timestamp()) and e["late"] == 1 and e["doubtful"] == 0
    assert e["message"] == "Shutdown sent, outside allowed hours"


def test_a_prompt_event_is_not_late(hub: Hub) -> None:
    _, token = hub.pair()
    hub.clock.advance(minutes=10)
    send(hub, token, event("e1", at=hub.clock.now - timedelta(minutes=4)))
    assert stored(hub)[0]["late"] == 0


def test_an_event_sent_twice_is_stored_once(hub: Hub) -> None:
    _, token = hub.pair()
    hub.clock.advance(minutes=1)
    batch = [event("a1", at=hub.clock.now), event("a2", "warning", at=hub.clock.now)]
    assert send(hub, token, *batch) == {"a1": "stored", "a2": "stored"}
    assert send(hub, token, *batch) == {"a1": "duplicate", "a2": "duplicate"}  # the reply was lost: sent again
    assert send(hub, token, event("a3", at=hub.clock.now), event("a3", at=hub.clock.now)) == {"a3": "duplicate"}
    assert len(stored(hub)) == 3


def test_event_types_an_agent_may_not_report_are_rejected(hub: Hub) -> None:
    _, token = hub.pair()
    hub.clock.advance(minutes=1)
    at = hub.clock.now
    results = send(
        hub,
        token,
        event("ok", "power_on_outside", at),
        event("b", "block_off", at),
        event("m", "monitor_started", at),
        event("p", "agent_unpaired", at),
        event("x", "made_up", at),
    )
    assert results == {"ok": "stored", "b": "rejected", "m": "rejected", "p": "rejected", "x": "rejected"}
    assert [e["type"] for e in hub.web.get("/api/events").json() if e["type"] != "agent_paired"] == ["power_on_outside"]


def test_a_wrong_clock_is_reported_where_parents_see_it(hub: Hub) -> None:
    """#17: the agent reports a clock that was set back or was off from the hub's. Parents see it (it isn't a System
    event), in the Enforcement row, and the wording is the agent's, which never blames the child."""
    assert db.EVENT_TYPES["clock_wrong"] == "PC clock was wrong"
    assert db.EVENT_CATEGORIES["clock_wrong"] == "enforcement" and "clock_wrong" not in db.SYSTEM_EVENTS
    _, token = hub.pair()
    hub.clock.advance(minutes=1)
    message = "PC clock was 3 hours behind the hub's (set back, or the clock battery may be flat)"
    assert send(hub, token, event("c1", "clock_wrong", hub.clock.now, message)) == {"c1": "stored"}
    (e,) = stored(hub)
    assert e["type"] == "clock_wrong" and e["message"] == message


def test_future_and_pre_pairing_times_are_doubtful(hub: Hub) -> None:
    _, token = hub.pair()
    paired = hub.clock.now
    hub.clock.advance(hours=1)
    received = int(hub.clock.now.timestamp())
    future = hub.clock.now + timedelta(minutes=6)
    before = paired - timedelta(days=3)
    send(hub, token, event("f", at=future), event("b", at=before), event("ok", at=hub.clock.now + timedelta(minutes=4)))
    by_claim = {e["claimed_ts"]: e for e in stored(hub)}
    for claimed in (future, before):
        e = by_claim[int(claimed.timestamp())]
        assert e["doubtful"] == 1 and e["ts"] == received and e["late"] == 0  # stored when it arrived
    assert by_claim[int((hub.clock.now + timedelta(minutes=4)).timestamp())]["doubtful"] == 0


def test_batch_and_text_limits(hub: Hub) -> None:
    _, token = hub.pair()
    client = hub.agent(token=token)
    many = [event(f"e{i}") for i in range(101)]
    assert client.post("/agent/v1/events", json={"events": many}).status_code == 422
    assert client.post("/agent/v1/events", json={"events": [event("t", message="x" * 201)]}).status_code == 422
    assert client.post("/agent/v1/events", json={"events": [event("bad id!")]}).status_code == 422
    assert client.post("/agent/v1/events", json={"events": [event("t", message="x" * 200)]}).status_code == 200


def test_a_large_body_is_refused(hub: Hub) -> None:
    _, token = hub.pair()
    big = json.dumps({"events": [], "pad": "x" * 70_000})
    r = hub.agent(token=token).post("/agent/v1/events", content=big, headers={"Content-Type": "application/json"})
    assert r.status_code == 413


def test_a_large_chunked_body_is_refused(hub: Hub) -> None:
    _, token = hub.pair()

    def chunks() -> Iterator[bytes]:  # no Content-Length: sent chunked
        yield b'{"events": [], "pad": "'
        for _ in range(100):
            yield b"x" * 1000
        yield b'"}'

    r = hub.agent(token=token).post("/agent/v1/events", content=chunks(), headers={"Content-Type": "application/json"})
    assert r.status_code == 413
    json_type = {"Content-Type": "application/json"}
    small = hub.agent(token=token).post("/agent/v1/events", content=iter([b'{"events": ', b"[]}"]), headers=json_type)
    assert small.status_code == 200  # a small chunked body is read and handed on


def test_agent_text_is_stored_as_given_for_the_page_to_escape(hub: Hub) -> None:
    _, token = hub.pair()
    hub.clock.advance(minutes=1)
    send(hub, token, event("h", at=hub.clock.now, message='<img src=x onerror="alert(1)">'))
    assert stored(hub)[0]["message"] == '<img src=x onerror="alert(1)">'  # app.js shows it with esc()


# ---------- commands ----------


def queue(hub: Hub, agent_id: int, text: str = "Dinner in 10 minutes", minutes: int = 30) -> int:
    now = int(hub.clock.now.timestamp())
    return hub.db.queue_command(agent_id, "message", text, "alex", now, now + minutes * 60)


def test_commands_are_sent_until_acknowledged(hub: Hub) -> None:
    agent_id, token = hub.pair()
    cid = queue(hub, agent_id)
    plan = hub.checkin(token).json()
    assert plan["commands"] == [
        {"id": cid, "type": "message", "text": "Dinner in 10 minutes", "expires_at": "2026-12-15T17:30:00Z"}
    ]
    assert hub.checkin(token).json()["commands"][0]["id"] == cid  # still there until acknowledged
    ack = hub.agent(token=token).post(f"/agent/v1/commands/{cid}/ack", json={"result": "shown"})
    assert ack.status_code == 200
    assert hub.checkin(token).json()["commands"] == []
    sent = [e for e in hub.web.get("/api/events").json() if e["type"] == "message_sent"]
    assert [(e["message"], e["user"]) for e in sent] == [("Dinner in 10 minutes", "alex")]
    # Acknowledging again is harmless and logs nothing more
    assert hub.agent(token=token).post(f"/agent/v1/commands/{cid}/ack", json={"result": "shown"}).status_code == 200
    assert hub.event_types().count("message_sent") == 1


def test_not_shown_logs_nothing(hub: Hub) -> None:
    agent_id, token = hub.pair()
    cid = queue(hub, agent_id)
    r = hub.agent(token=token).post(f"/agent/v1/commands/{cid}/ack", json={"result": "not_shown"})
    assert r.status_code == 200
    assert "message_sent" not in hub.event_types()
    assert hub.checkin(token).json()["commands"] == []
    bad = hub.agent(token=token).post(f"/agent/v1/commands/{cid}/ack", json={"result": "maybe"})
    assert bad.status_code == 422


def test_expired_commands_are_not_sent(hub: Hub) -> None:
    agent_id, token = hub.pair()
    queue(hub, agent_id, minutes=5)
    hub.clock.advance(minutes=6)
    assert hub.checkin(token).json()["commands"] == []


def test_a_pc_can_only_acknowledge_its_own_commands(hub: Hub) -> None:
    _, token = hub.pair()
    other = hub.db.add_agent(agents.hash_token(agents.new_token()), int(hub.clock.now.timestamp()))
    theirs = queue(hub, other, "For the other PC")
    r = hub.agent(token=token).post(f"/agent/v1/commands/{theirs}/ack", json={"result": "shown"})
    assert r.status_code == 404
    assert hub.agent(token=token).post("/agent/v1/commands/99999/ack", json={"result": "shown"}).status_code == 404
    assert "message_sent" not in hub.event_types()
    assert [c["id"] for c in hub.db.pending_commands(other, int(hub.clock.now.timestamp()))] == [theirs]
    assert hub.checkin(token).json()["commands"] == []  # and it's never sent to this PC


# ---------- the two kinds of credential stay apart ----------


def test_agent_routes_ignore_session_cookies(hub: Hub) -> None:
    hub.pair()
    cookie = hub.web.cookies.get("pcmonitor_session")
    assert cookie  # the admin is signed in to the dashboard
    client = hub.agent()
    client.cookies.set("pcmonitor_session", cookie)
    r = client.post("/agent/v1/checkin", json={"version": "1", "clock": hub.clock.now.isoformat()}, headers=H)
    assert r.status_code == 401


def test_web_routes_refuse_agent_credentials(hub: Hub) -> None:
    _, token = hub.pair()
    hub.web.post("/api/logout", headers=H)
    bearer = {"Authorization": f"Bearer {token}"} | H
    assert hub.web.get("/api/status", headers=bearer).status_code == 401
    assert hub.web.get("/api/events", headers=bearer).status_code == 401
    assert hub.web.post("/api/block", json={"active": True}, headers=bearer).status_code == 401


def test_the_web_port_refuses_agent_routes(hub: Hub) -> None:
    _, token = hub.pair()
    bearer = {"Authorization": f"Bearer {token}"}
    for path in ("/agent/v1/checkin", "/agent/v1/pair", "/agent/v1/events"):
        r = hub.web.post(path, json={}, headers=bearer)
        assert r.status_code == 404 and "HTTPS agent port" in r.json()["detail"]
    assert hub.agent(token=token).get("/api/status").status_code == 404  # and the agent port has no dashboard
