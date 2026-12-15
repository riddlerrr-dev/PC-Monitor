"""Pairing a PC with the hub, its credential, and unpairing (docs/decisions/0002-agent-api.md)."""

from __future__ import annotations

import logging

import pytest

from app import agents
from tests.conftest import H, Hub


def wrong(code: str) -> str:
    return f"{(int(code) + 1) % 10**6:06d}"


def test_a_good_code_pairs_and_the_token_works(hub: Hub) -> None:
    agent_id, token = hub.pair()
    assert len(token) >= 43  # 32 random bytes
    assert hub.checkin(token).status_code == 200
    assert hub.db.get_agent(agent_id)["token_hash"] == agents.hash_token(token)  # only the hash is stored
    assert token not in str(hub.db.paired_agents())
    assert "agent_paired" in hub.event_types()
    assert hub.web.get("/api/agents").json()["code"] is None  # used up


def test_an_expired_code_is_refused(hub: Hub) -> None:
    code = hub.code()
    hub.clock.advance(minutes=10, seconds=1)
    assert hub.agent().post("/agent/v1/pair", json={"code": code}).status_code == 401
    assert hub.web.get("/api/agents").json()["code"] is None


def test_a_code_works_only_once(hub: Hub) -> None:
    code = hub.code()
    assert hub.agent().post("/agent/v1/pair", json={"code": code}).status_code == 200
    assert hub.agent().post("/agent/v1/pair", json={"code": code}).status_code == 401


def test_a_wrong_code_is_refused_and_the_right_one_still_works(hub: Hub) -> None:
    code = hub.code()
    r = hub.agent().post("/agent/v1/pair", json={"code": wrong(code)})
    assert r.status_code == 401 and "token" not in r.json()
    assert hub.agent().post("/agent/v1/pair", json={"code": code}).status_code == 200


def test_five_wrong_codes_from_anywhere_cancel_the_code(hub: Hub) -> None:
    code = hub.code()
    for i in range(agents.CODE_WRONG_LIMIT):  # each from a different address
        assert hub.agent(f"192.0.2.{i + 1}").post("/agent/v1/pair", json={"code": wrong(code)}).status_code == 401
    assert hub.agent().post("/agent/v1/pair", json={"code": code}).status_code == 401  # too late: cancelled
    assert hub.web.get("/api/agents").json()["code"] is None
    assert "pairing_code_cancelled" in hub.event_types()
    assert not hub.db.paired_agents()


def test_one_address_is_limited_across_codes(hub: Hub) -> None:
    for _ in range(agents.ADDRESS_LIMIT // agents.CODE_WRONG_LIMIT):
        code = hub.code()
        for _ in range(agents.CODE_WRONG_LIMIT):
            hub.agent().post("/agent/v1/pair", json={"code": wrong(code)})
    code = hub.code()
    r = hub.agent().post("/agent/v1/pair", json={"code": code})
    assert r.status_code == 429  # even the right code, from this address
    assert hub.agent("192.0.2.99").post("/agent/v1/pair", json={"code": code}).status_code == 200


def test_a_new_code_replaces_the_old_one(hub: Hub) -> None:
    old = hub.code()
    new = hub.code()
    while new == old:  # one in a million
        new = hub.code()
    assert hub.agent().post("/agent/v1/pair", json={"code": old}).status_code == 401
    assert hub.agent().post("/agent/v1/pair", json={"code": new}).status_code == 200


def test_cancelling_the_code(hub: Hub) -> None:
    code = hub.code()
    assert hub.web.delete("/api/agents/pairing-code", headers=H).status_code == 200
    assert hub.agent().post("/agent/v1/pair", json={"code": code}).status_code == 401


def test_pairing_is_refused_while_a_pc_that_checked_in_is_paired(hub: Hub) -> None:
    _, token = hub.pair()
    assert hub.checkin(token).status_code == 200
    r = hub.web.post("/api/agents/pairing-code", headers=H)
    assert r.status_code == 409 and "Unpair" in r.json()["detail"]
    assert hub.web.get("/api/agents").json()["can_pair"] is False
    # Even with a code that exists (made before the PC checked in for the first time)
    code = hub.app.state.services.agents.codes.new().value
    assert hub.agent().post("/agent/v1/pair", json={"code": code}).status_code == 409
    assert hub.checkin(token).status_code == 200  # the paired PC is unaffected


def test_a_pairing_that_never_checked_in_is_replaced(hub: Hub) -> None:
    """The reply to /pair was lost: the PC has no token, but the hub has a pairing. It mustn't lock the hub."""
    first_id, first = hub.pair()
    overview = hub.web.get("/api/agents").json()
    assert overview["pc"]["last_checkin"] is None and overview["can_pair"] is True
    second_id, second = hub.pair()  # a new code is allowed
    assert second_id != first_id
    assert hub.checkin(first).status_code == 401  # the lost token is revoked
    assert hub.checkin(second).status_code == 200
    assert [a["id"] for a in hub.db.paired_agents()] == [second_id]
    messages = [e["message"] for e in hub.web.get("/api/events").json() if e["type"] == "agent_paired"]
    assert "replaces a pairing that never checked in" in messages[0]


@pytest.mark.parametrize(
    "header",
    [None, "Basic dXNlcjpwYXNz", "Bearer", "Bearer not-a-token", "Bearer " + "A" * 43, "bearer " + "x" * 200],
)
def test_bad_credentials_are_refused(hub: Hub, header: str | None) -> None:
    hub.pair()
    headers = {"Authorization": header} if header else {}
    r = hub.agent().post(
        "/agent/v1/checkin", json={"version": "1", "clock": hub.clock.now.isoformat()}, headers=headers
    )
    assert r.status_code == 401
    assert r.headers["www-authenticate"] == "Bearer"


def test_unpairing_revokes_the_token(hub: Hub) -> None:
    agent_id, token = hub.pair()
    assert hub.checkin(token).status_code == 200
    assert hub.web.delete(f"/api/agents/{agent_id}", headers=H).status_code == 200
    assert hub.checkin(token).status_code == 401
    assert hub.db.get_agent(agent_id)["token_hash"] is None  # deleted, not just flagged
    unpaired = [e for e in hub.web.get("/api/events").json() if e["type"] == "agent_unpaired"]
    assert unpaired and unpaired[0]["user"] == "alex"
    assert hub.web.get("/api/agents").json()["pc"] is None
    assert hub.web.delete(f"/api/agents/{agent_id}", headers=H).status_code == 404
    hub.pair()  # and a PC can pair again


def test_only_admins_manage_pairing_and_see_its_events(hub: Hub) -> None:
    hub.pair()
    hub.web.post("/api/users", json={"username": "mum", "password": "password1"}, headers=H)
    hub.web.post("/api/logout", headers=H)
    hub.web.post("/api/login", json={"username": "mum", "password": "password1"}, headers=H)
    assert hub.web.get("/api/agents").status_code == 403
    assert hub.web.post("/api/agents/pairing-code", headers=H).status_code == 403
    assert hub.web.delete("/api/agents/1", headers=H).status_code == 403
    assert "agent_paired" not in hub.event_types()  # a System event


def test_codes_and_tokens_never_reach_the_log(hub: Hub, caplog: pytest.LogCaptureFixture) -> None:
    caplog.set_level(logging.DEBUG)
    code = hub.code()
    hub.agent().post("/agent/v1/pair", json={"code": wrong(code)})
    r = hub.agent().post("/agent/v1/pair", json={"code": "not-a-code-at-all"})
    assert "not-a-code" not in r.text
    agent_id, token = hub.pair()
    hub.checkin(token)
    hub.checkin(token, version="bad version!")
    hub.web.delete(f"/api/agents/{agent_id}", headers=H)
    hub.checkin(token)
    assert code not in caplog.text and token not in caplog.text
    assert agents.hash_token(token) not in caplog.text
