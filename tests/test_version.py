"""The "Server updated" event, and who gets to see which version is running."""

import sqlite3

import pytest
from fastapi.testclient import TestClient

from app import version
from app.config import Config
from app.db import Database
from app.main import create_app
from app.version import Version

H = {"X-Requested-With": "pcmonitor"}
OLD = Version("5a4bc34" + "0" * 33, "2026-12-01T10:00:00+00:00")
NEW = Version("3fb88e8" + "0" * 33, "2026-12-14T10:00:00+00:00")


def updates(db):
    return [e["message"] for e in db.recent_events() if e["type"] == "server_updated"]


def start(tmp_path, db, build):
    """Start the server once, as after `docker compose up`."""
    config = Config(data_dir=tmp_path, pc_host="192.0.2.10", pc_ssh_user="x", dry_run=True, secret_key="test")
    with TestClient(create_app(config, db=db, run_monitor=False, build=build)):
        pass


def test_first_start_does_not_claim_an_update(tmp_path):
    db = Database(":memory:")
    start(tmp_path, db, OLD)
    assert updates(db) == []


def test_new_version_is_logged_once(tmp_path):
    db = Database(":memory:")
    start(tmp_path, db, OLD)
    start(tmp_path, db, NEW)
    start(tmp_path, db, NEW)
    assert updates(db) == ["Updated from 5a4bc34 to 3fb88e8"]


def test_uncommitted_changes_are_marked(tmp_path):
    db = Database(":memory:")
    start(tmp_path, db, NEW)
    start(tmp_path, db, Version(NEW.commit, NEW.date, modified=True))
    assert updates(db) == ["Updated from 3fb88e8 to 3fb88e8 (modified)"]


def test_unknown_version_keeps_the_last_known_one(tmp_path):
    db = Database(":memory:")
    start(tmp_path, db, OLD)
    start(tmp_path, db, None)
    assert updates(db) == []
    start(tmp_path, db, NEW)
    assert updates(db) == ["Updated from 5a4bc34 to 3fb88e8"]


@pytest.mark.parametrize("saved", ["not json", '"3fb88e8"', "[]", '{"commit": "5a4bc34"}'])
def test_malformed_saved_version_is_replaced_without_an_event(tmp_path, saved):
    db = Database(":memory:")
    db._write("INSERT INTO settings(key, value) VALUES(?, ?)", (version.SAVED_KEY, saved))
    start(tmp_path, db, NEW)
    assert updates(db) == []
    assert db.get_internal(version.SAVED_KEY)["commit"] == NEW.commit


def test_database_error_while_recording_does_not_stop_the_server(tmp_path, monkeypatch, caplog):
    def broken(key):
        raise sqlite3.OperationalError("disk I/O error")

    db = Database(":memory:")
    monkeypatch.setattr(db, "get_internal", broken)
    start(tmp_path, db, NEW)
    assert "couldn't record the server version" in caplog.text


@pytest.fixture
def app(tmp_path):
    db = Database(":memory:")
    start(tmp_path, db, OLD)
    config = Config(data_dir=tmp_path, pc_host="192.0.2.10", pc_ssh_user="x", dry_run=True, secret_key="test")
    with TestClient(create_app(config, db=db, run_monitor=False, build=NEW)) as client:
        client.post("/api/setup", json={"username": "alex", "password": "password123"}, headers=H)
        client.post("/api/users", json={"username": "mum", "password": "password123"}, headers=H)
        yield client, db


def sign_in(client, username):
    client.post("/api/login", json={"username": username, "password": "password123"}, headers=H)


def seen_types(client):
    history = client.get("/api/history").json()["events"]
    return {e["type"] for e in client.get("/api/events").json() + history}


def test_only_admins_see_the_update_and_the_version(app):
    client, _ = app
    assert "server_updated" in seen_types(client)
    assert client.get("/api/settings").json()["version"] == {"commit": NEW.commit, "date": NEW.date, "label": "3fb88e8"}
    sign_in(client, "mum")
    assert "server_updated" not in seen_types(client)
    settings = client.get("/api/settings").json()
    assert "version" not in settings and "server_version" not in settings


def test_saving_settings_leaves_the_saved_version_alone(app):
    client, db = app
    before = db.get_internal(version.SAVED_KEY)
    body = client.get("/api/settings").json()
    assert "server_version" not in body
    assert client.put("/api/settings", json=body | {"server_version": None}, headers=H).status_code == 200
    assert db.get_internal(version.SAVED_KEY) == before


def test_load(tmp_path):
    path = tmp_path / "version.json"
    assert version.load(path) is None  # running from source
    for bad in ("{}", "not json", "[]"):
        path.write_text(bad)
        assert version.load(path) is None
    path.write_text('{"commit": "3fb88e8abc", "date": "2026-12-14T10:00:00+00:00", "modified": true}')
    loaded = version.load(path)
    assert loaded and loaded.label == "3fb88e8 (modified)"
