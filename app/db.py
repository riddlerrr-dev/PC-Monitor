"""SQLite storage: users, status samples, events, settings and paired PCs (agents)."""

from __future__ import annotations

import copy
import json
import sqlite3
import threading
import time
from pathlib import Path
from typing import Any

DAYS = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"]

DEFAULT_SETTINGS: dict[str, Any] = {
    # Per-day allowed window. mode: "window" (start-end), "all" (all day), "none" (not allowed).
    # If end <= start the window runs past midnight into the next day.
    "schedule": {
        **{d: {"mode": "window", "start": "16:00", "end": "21:00"} for d in DAYS[:4]},
        "fri": {"mode": "window", "start": "16:00", "end": "22:30"},
        "sat": {"mode": "window", "start": "09:00", "end": "22:30"},
        "sun": {"mode": "window", "start": "09:00", "end": "21:00"},
    },
    # Holiday mode replaces every day's rule while enabled (optionally until a date, inclusive).
    "holiday": {"enabled": False, "mode": "window", "start": "09:00", "end": "23:00", "until": None},
    "block": {"active": False, "until": None, "by": None},
    "extension": {"from": None, "until": None, "by": None},
    "warnings": [15, 5, 1],  # minutes before the end of allowed time
    "grace_seconds": 60,  # countdown when it's switched on outside allowed time
    "enforcement_enabled": True,  # master switch: monitor only when off
    "notify": {
        "ntfy_url": "",  # e.g. https://ntfy.sh/some-long-random-topic
        "ntfy_token": "",
        "events": ["power_on_outside", "ssh_unreachable", "shutdown_failed", "monitor_stalled"],
    },
}

# Rows in the settings table that the app keeps for itself. get_settings() leaves them out, so they're never
# sent to a browser or overwritten by saving settings.
INTERNAL_KEYS = frozenset({"server_version"})

# Event types and the labels shown for them in the UI
EVENT_TYPES = {
    "power_on": "Turned on",
    "power_on_outside": "Turned on outside allowed time",
    "power_off": "Turned off",
    "warning": "Warning sent",
    "shutdown_sent": "Shutdown sent",
    "shutdown_failed": "Shutdown failed",
    "ssh_unreachable": "On, but SSH not responding",
    "ssh_restored": "SSH responding again",
    "block_on": "Blocked",
    "block_off": "Unblocked",
    "extension": "Extra time",
    "schedule_changed": "Schedule changed",
    "holiday_on": "Holiday mode on",
    "holiday_off": "Holiday mode off",
    "settings_changed": "Settings changed",
    "enforcement_off": "Enforcement paused",
    "enforcement_on": "Enforcement resumed",
    "monitor_started": "Monitor started",
    "monitor_stalled": "Monitor not responding",
    "server_updated": "Server updated",
    "message_sent": "Message sent",
    "agent_paired": "PC paired",
    "agent_unpaired": "PC unpaired",
    "pairing_code_cancelled": "Pairing code cancelled",
    "clock_wrong": "PC clock was wrong",
}

# What each event is about, which decides where it appears in the graph and who sees it.
# "power" events aren't drawn as markers: the power chart already shows on and off.
EVENT_CATEGORIES: dict[str, str] = {
    "warning": "enforcement",
    "shutdown_sent": "enforcement",
    "power_on_outside": "enforcement",
    "clock_wrong": "enforcement",
    "block_on": "changes",
    "block_off": "changes",
    "extension": "changes",
    "schedule_changed": "changes",
    "holiday_on": "changes",
    "holiday_off": "changes",
    "settings_changed": "changes",
    "enforcement_on": "changes",
    "enforcement_off": "changes",
    "ssh_unreachable": "system",
    "ssh_restored": "system",
    "shutdown_failed": "system",
    "monitor_started": "system",
    "monitor_stalled": "system",
    "server_updated": "system",
    "agent_paired": "system",
    "agent_unpaired": "system",
    "pairing_code_cancelled": "system",
    "message_sent": "messages",
    "power_on": "power",
    "power_off": "power",
}
# Technical events only admins see: whoever looks after the server, not the parents.
SYSTEM_EVENTS = frozenset(t for t, c in EVENT_CATEGORIES.items() if c == "system")

SCHEMA = """
CREATE TABLE IF NOT EXISTS users (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    username TEXT UNIQUE NOT NULL COLLATE NOCASE,
    password_hash TEXT NOT NULL,
    is_admin INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS samples (
    ts INTEGER NOT NULL,
    online INTEGER NOT NULL,
    ssh INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS samples_ts ON samples(ts);
CREATE TABLE IF NOT EXISTS events (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    ts INTEGER NOT NULL,
    type TEXT NOT NULL,
    message TEXT NOT NULL DEFAULT '',
    user TEXT
);
CREATE INDEX IF NOT EXISTS events_ts ON events(ts);
CREATE TABLE IF NOT EXISTS settings (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
);
-- PCs paired with the agent (docs/decisions/0002-agent-api.md). Kept after unpairing, so old events still say
-- which PC they came from; unpairing deletes the token's hash.
CREATE TABLE IF NOT EXISTS agents (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    token_hash TEXT,
    paired_at INTEGER NOT NULL,
    unpaired_at INTEGER,
    version TEXT,
    last_checkin INTEGER,
    agent_clock INTEGER
);
CREATE TABLE IF NOT EXISTS agent_commands (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    agent_id INTEGER NOT NULL REFERENCES agents(id),
    type TEXT NOT NULL,
    text TEXT NOT NULL,
    by TEXT,
    created_at INTEGER NOT NULL,
    expires_at INTEGER NOT NULL,
    acked_at INTEGER,
    result TEXT
);
"""

# Added to events for the agent. Existing databases get them at start-up; hub events leave them empty.
EVENT_COLUMNS = {
    "agent_id": "INTEGER",  # the PC that reported it
    "agent_event_id": "TEXT",  # the agent's own id, so a batch sent twice is stored once
    "claimed_ts": "INTEGER",  # the time the agent gave
    "received_ts": "INTEGER",  # when the hub got it
    "late": "INTEGER NOT NULL DEFAULT 0",  # arrived well after it happened
    "doubtful": "INTEGER NOT NULL DEFAULT 0",  # the agent's time looked wrong, so it's stored at received_ts
}
INDEXES = """
CREATE UNIQUE INDEX IF NOT EXISTS events_agent_event ON events(agent_id, agent_event_id);
CREATE INDEX IF NOT EXISTS agent_commands_agent ON agent_commands(agent_id, acked_at);
"""
EVENT_FIELDS = "id, ts, type, message, user, late, doubtful, claimed_ts"

Row = dict[str, Any]


class Database:
    """One SQLite connection, shared by the web requests and the monitor loop.

    Each instance is independent, so tests can create one per test (or use ":memory:").
    """

    def __init__(self, path: Path | str) -> None:
        self._lock = threading.RLock()
        self._conn = sqlite3.connect(str(path), check_same_thread=False)
        self._conn.row_factory = sqlite3.Row
        if str(path) != ":memory:":
            self._conn.execute("PRAGMA journal_mode=WAL")
        self._conn.executescript(SCHEMA)
        have = {r["name"] for r in self._conn.execute("PRAGMA table_info(events)")}
        for name, kind in EVENT_COLUMNS.items():
            if name not in have:
                self._conn.execute(f"ALTER TABLE events ADD COLUMN {name} {kind}")
        self._conn.executescript(INDEXES)
        self._conn.commit()

    def close(self) -> None:
        with self._lock:
            self._conn.close()

    def _write(self, sql: str, params: tuple[Any, ...] = ()) -> sqlite3.Cursor:
        with self._lock:
            cur = self._conn.execute(sql, params)
            self._conn.commit()
            return cur

    def _all(self, sql: str, params: tuple[Any, ...] = ()) -> list[Row]:
        with self._lock:
            return [dict(r) for r in self._conn.execute(sql, params).fetchall()]

    def _one(self, sql: str, params: tuple[Any, ...] = ()) -> Row | None:
        with self._lock:
            r = self._conn.execute(sql, params).fetchone()
        return dict(r) if r else None

    # ---------- settings ----------

    def get_settings(self) -> dict[str, Any]:
        """Stored settings merged over the defaults (so new settings appear automatically)."""
        rows = self._all("SELECT key, value FROM settings")
        stored = {r["key"]: json.loads(r["value"]) for r in rows if r["key"] not in INTERNAL_KEYS}
        out = copy.deepcopy(DEFAULT_SETTINGS)
        for k, v in stored.items():
            if isinstance(out.get(k), dict) and isinstance(v, dict):
                out[k].update(v)
            else:
                out[k] = v
        return out

    def get_internal(self, key: str) -> Any:
        """One of the INTERNAL_KEYS, or None if it hasn't been saved."""
        row = self._one("SELECT value FROM settings WHERE key = ?", (key,))
        return json.loads(row["value"]) if row else None

    def set_setting(self, key: str, value: Any) -> None:
        self._write(
            "INSERT INTO settings(key, value) VALUES(?, ?) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
            (key, json.dumps(value)),
        )

    # ---------- samples & events ----------

    def add_sample(self, ts: int, online: bool, ssh: bool) -> None:
        self._write("INSERT INTO samples(ts, online, ssh) VALUES(?,?,?)", (ts, int(online), int(ssh)))

    def add_samples(self, rows: list[tuple[int, bool, bool]]) -> None:
        with self._lock:
            self._conn.executemany(
                "INSERT INTO samples(ts, online, ssh) VALUES(?,?,?)", [(t, int(o), int(s)) for t, o, s in rows]
            )
            self._conn.commit()

    def samples_between(self, start: int, end: int) -> list[Row]:
        return self._all("SELECT ts, online, ssh FROM samples WHERE ts >= ? AND ts <= ? ORDER BY ts", (start, end))

    def last_sample_before(self, ts: int) -> Row | None:
        return self._one("SELECT ts, online, ssh FROM samples WHERE ts < ? ORDER BY ts DESC LIMIT 1", (ts,))

    def add_event(
        self, type_: str, message: str = "", user: str | None = None, ts: int | None = None, agent_id: int | None = None
    ) -> Row:
        ts = ts or int(time.time())
        cur = self._write(
            "INSERT INTO events(ts, type, message, user, agent_id) VALUES(?,?,?,?,?)",
            (ts, type_, message, user, agent_id),
        )
        return {"id": cur.lastrowid, "ts": ts, "type": type_, "message": message, "user": user}

    def add_agent_event(
        self,
        agent_id: int,
        agent_event_id: str,
        type_: str,
        message: str,
        *,
        ts: int,
        claimed_ts: int,
        received_ts: int,
        late: bool,
        doubtful: bool,
    ) -> bool:
        """Store an event an agent reported. False if this PC already sent one with that id (stored once)."""
        cur = self._write(
            "INSERT OR IGNORE INTO events(ts, type, message, agent_id, agent_event_id, claimed_ts, received_ts, late,"
            " doubtful) VALUES(?,?,?,?,?,?,?,?,?)",
            (ts, type_, message, agent_id, agent_event_id, claimed_ts, received_ts, int(late), int(doubtful)),
        )
        return cur.rowcount == 1

    def events_between(self, start: int, end: int, exclude: frozenset[str] = frozenset()) -> list[Row]:
        skip = ",".join("?" * len(exclude))
        return self._all(
            f"SELECT {EVENT_FIELDS} FROM events WHERE ts >= ? AND ts <= ?"
            + (f" AND type NOT IN ({skip})" if exclude else "")
            + " ORDER BY ts, id",
            (start, end, *sorted(exclude)),
        )

    def recent_events(self, limit: int = 100, exclude: frozenset[str] = frozenset()) -> list[Row]:
        skip = ",".join("?" * len(exclude))
        return self._all(
            f"SELECT {EVENT_FIELDS} FROM events"
            + (f" WHERE type NOT IN ({skip})" if exclude else "")
            + " ORDER BY ts DESC, id DESC LIMIT ?",
            (*sorted(exclude), limit),
        )

    # ---------- agents (docs/decisions/0002-agent-api.md) ----------

    def add_agent(self, token_hash: str, paired_at: int) -> int:
        cur = self._write("INSERT INTO agents(token_hash, paired_at) VALUES(?, ?)", (token_hash, paired_at))
        return int(cur.lastrowid or 0)

    def paired_agents(self) -> list[Row]:
        """PCs whose token still works, oldest first."""
        return self._all("SELECT * FROM agents WHERE token_hash IS NOT NULL ORDER BY id")

    def get_agent(self, agent_id: int) -> Row | None:
        return self._one("SELECT * FROM agents WHERE id = ?", (agent_id,))

    def unpair_agent(self, agent_id: int, ts: int) -> bool:
        """Delete the PC's token hash at once. False if it wasn't paired."""
        cur = self._write(
            "UPDATE agents SET token_hash = NULL, unpaired_at = ? WHERE id = ? AND token_hash IS NOT NULL",
            (ts, agent_id),
        )
        return cur.rowcount == 1

    def record_checkin(self, agent_id: int, ts: int, version: str, agent_clock: int) -> None:
        self._write(
            "UPDATE agents SET last_checkin = ?, version = ?, agent_clock = ? WHERE id = ?",
            (ts, version, agent_clock, agent_id),
        )

    def queue_command(
        self, agent_id: int, type_: str, text: str, by: str | None, created_at: int, expires_at: int
    ) -> int:
        cur = self._write(
            "INSERT INTO agent_commands(agent_id, type, text, by, created_at, expires_at) VALUES(?,?,?,?,?,?)",
            (agent_id, type_, text, by, created_at, expires_at),
        )
        return int(cur.lastrowid or 0)

    def pending_commands(self, agent_id: int, now: int) -> list[Row]:
        """Commands for this PC that haven't been acknowledged and haven't expired, oldest first."""
        return self._all(
            "SELECT id, type, text, expires_at FROM agent_commands"
            " WHERE agent_id = ? AND acked_at IS NULL AND expires_at > ? ORDER BY id",
            (agent_id, now),
        )

    def ack_command(self, agent_id: int, command_id: int, result: str, ts: int) -> tuple[Row | None, bool]:
        """Acknowledge one of this PC's commands. Returns (the command or None if it isn't this PC's, whether this
        was the first acknowledgement)."""
        with self._lock:
            row = self._one("SELECT * FROM agent_commands WHERE id = ? AND agent_id = ?", (command_id, agent_id))
            if row is None:
                return None, False
            cur = self._write(
                "UPDATE agent_commands SET acked_at = ?, result = ? WHERE id = ? AND acked_at IS NULL",
                (ts, result, command_id),
            )
            return row, cur.rowcount == 1

    # ---------- users ----------

    def list_users(self) -> list[Row]:
        return self._all("SELECT id, username, is_admin, created_at FROM users ORDER BY id")

    def get_user(self, user_id: int) -> Row | None:
        return self._one("SELECT * FROM users WHERE id = ?", (user_id,))

    def get_user_by_name(self, username: str) -> Row | None:
        return self._one("SELECT * FROM users WHERE username = ?", (username,))

    def create_user(self, username: str, password_hash: str, is_admin: bool) -> int:
        cur = self._write(
            "INSERT INTO users(username, password_hash, is_admin, created_at) VALUES(?,?,?,?)",
            (username, password_hash, int(is_admin), int(time.time())),
        )
        return int(cur.lastrowid or 0)

    def set_password(self, user_id: int, password_hash: str) -> None:
        self._write("UPDATE users SET password_hash = ? WHERE id = ?", (password_hash, user_id))

    def delete_user(self, user_id: int) -> None:
        self._write("DELETE FROM users WHERE id = ?", (user_id,))

    def user_count(self) -> int:
        row = self._one("SELECT COUNT(*) AS n FROM users")
        return int(row["n"]) if row else 0
