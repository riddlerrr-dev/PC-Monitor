"""The hub's side of the Windows agent: pairing codes, tokens, the plan sent at check-in, and the events and
acknowledgements agents report. The protocol is in docs/decisions/0002-agent-api.md.

Everything is reached through `AgentHub`, which the app factory builds with the database, config, hub key and
clock, so tests can drive it with a fake clock. Pairing codes and tokens are never logged.
"""

from __future__ import annotations

import hashlib
import hmac
import re
import secrets
import threading
from collections.abc import Callable
from dataclasses import dataclass, field
from datetime import UTC, datetime
from typing import Any, Literal
from zoneinfo import ZoneInfo

from . import policy
from .config import Config
from .db import DAYS, Database, Row
from .hubkey import HubKey
from .ratelimit import LoginLimiter

Clock = Callable[[], datetime]
Settings = dict[str, Any]

# Event types an agent may report. Never Changes events (block_off...) or the hub's own System events; later
# issues add theirs here. clock_wrong (#17): the PC's clock was set back, or was more than 5 minutes off the hub's.
AGENT_EVENT_TYPES = frozenset(
    {"power_on", "power_on_outside", "warning", "shutdown_sent", "shutdown_failed", "clock_wrong"}
)

CODE_SECONDS = 10 * 60  # a pairing code lasts this long
CODE_WRONG_LIMIT = 5  # wrong codes in total, from anywhere, before the code is cancelled
ADDRESS_LIMIT, ADDRESS_WINDOW = 10, 3600  # failed pairing tries per address, per hour
LATE_AFTER = 5 * 60  # an event received this long after its time is "reported late"
FUTURE_LIMIT = 5 * 60  # an event time this far ahead of the hub's clock isn't believed
TOKEN_RE = re.compile(r"^[A-Za-z0-9_-]{43}$")  # secrets.token_urlsafe(32)


class AgentError(Exception):
    """Refused, with the HTTP status and a message the caller may show."""

    def __init__(self, status: int, detail: str) -> None:
        super().__init__(detail)
        self.status, self.detail = status, detail


def new_token() -> str:
    return secrets.token_urlsafe(32)  # 32 random bytes


def hash_token(token: str) -> str:
    """A long random secret needs no slow hash: SHA-256 is enough to make a stolen database useless."""
    return hashlib.sha256(token.encode()).hexdigest()


def iso(dt: datetime) -> str:
    return dt.astimezone(UTC).strftime("%Y-%m-%dT%H:%M:%SZ")


# ---------- pairing codes ----------


@dataclass
class Code:
    value: str
    expires: float  # Unix time
    wrong: int = 0


Attempt = Literal["ok", "wrong", "none", "cancelled"]


class PairingCodes:
    """At most one code at a time, kept only in memory: a restart cancels it."""

    def __init__(self, clock: Clock) -> None:
        self.clock = clock
        self._code: Code | None = None
        self.lock = threading.RLock()

    def _now(self) -> float:
        return self.clock().timestamp()

    def new(self) -> Code:
        """Make a code, cancelling any other."""
        with self.lock:
            self._code = Code(f"{secrets.randbelow(10**6):06d}", self._now() + CODE_SECONDS)
            return self._code

    def cancel(self) -> None:
        with self.lock:
            self._code = None

    def current(self) -> Code | None:
        with self.lock:
            if self._code and self._code.expires <= self._now():
                self._code = None
            return self._code

    def attempt(self, given: str) -> Attempt:
        """Try a code. A right one is used up; the fifth wrong one cancels it."""
        with self.lock:
            code = self.current()
            if code is None:
                return "none"
            if hmac.compare_digest(given.encode(), code.value.encode()):
                self._code = None
                return "ok"
            code.wrong += 1
            if code.wrong >= CODE_WRONG_LIMIT:
                self._code = None
                return "cancelled"
            return "wrong"


# ---------- event times ----------


@dataclass(frozen=True)
class EventTime:
    ts: int  # the time the event is stored at
    late: bool
    doubtful: bool


def classify_time(claimed: int, received: int, paired_at: int) -> EventTime:
    """Believe the agent's time unless it's in the future or from before the PC was paired: then store the
    event at the time it arrived, and flag it."""
    if claimed > received + FUTURE_LIMIT or claimed < paired_at:
        return EventTime(received, late=False, doubtful=True)
    return EventTime(claimed, late=received - claimed > LATE_AFTER, doubtful=False)


@dataclass(frozen=True)
class Reported:
    id: str
    type: str
    time: datetime
    message: str


# ---------- the plan ----------


def _rule(r: dict[str, Any]) -> dict[str, str]:
    return {
        "mode": str(r.get("mode", "window")),
        "start": str(r.get("start", "00:00")),
        "end": str(r.get("end", "00:00")),
    }


def build_plan(now: datetime, settings: Settings, tz_name: str, tz: ZoneInfo, commands: list[Row]) -> dict[str, Any]:
    """What the agent is sent at each check-in. Built field by field, never by copying the settings, so nothing
    else (the ntfy address and token, who changed what) can leak into it."""
    windows, horizon = policy.allowed_windows(now, settings, tz)
    blocked = policy.block_active(now, settings, tz)
    block_until = policy.parse_dt(settings["block"].get("until"), tz) if blocked else None
    h = settings["holiday"]
    return {
        "hub_time": iso(now),
        "horizon": iso(horizon),
        "windows": [{"start": iso(s), "end": iso(e)} for s, e in windows],
        "warnings": [int(w) for w in settings.get("warnings") or []],
        "grace_seconds": int(settings.get("grace_seconds", 60)),
        "enforcement_enabled": bool(settings.get("enforcement_enabled", True)),
        "backup": {
            "time_zone": tz_name,
            "schedule": {d: _rule(settings["schedule"][d]) for d in DAYS},
            "holiday": {"enabled": bool(h.get("enabled")), **_rule(h), "until": h.get("until") or None},
            "block": {"active": blocked, "until": iso(block_until) if block_until else None},
        },
        "commands": [
            {
                "id": int(c["id"]),
                "type": str(c["type"]),
                "text": str(c["text"]),
                "expires_at": iso(datetime.fromtimestamp(c["expires_at"], UTC)),
            }
            for c in commands
        ],
    }


# ---------- the hub ----------


@dataclass
class AgentHub:
    config: Config
    db: Database
    key: HubKey
    clock: Clock
    codes: PairingCodes = field(init=False)
    limiter: LoginLimiter = field(default_factory=lambda: LoginLimiter(ADDRESS_LIMIT, ADDRESS_WINDOW))
    port_problem: str | None = None  # set by app/serve.py if the agent port couldn't be opened

    def __post_init__(self) -> None:
        self.codes = PairingCodes(self.clock)

    def _ts(self) -> int:
        return int(self.clock().timestamp())

    def problems(self) -> list[str]:
        return [p for p in (self.key.problem, self.port_problem) if p]

    def paired(self) -> Row | None:
        """The paired PC, if any (one per hub for now)."""
        rows = self.db.paired_agents()
        return rows[-1] if rows else None

    def settled(self) -> Row | None:
        """A paired PC that has checked in. One that never has may have lost the reply to pairing, so it
        doesn't stop a new pairing."""
        pc = self.paired()
        return pc if pc and pc["last_checkin"] is not None else None

    # ---------- from the dashboard ----------

    def new_code(self) -> Code:
        with self.codes.lock:
            if self.settled():
                raise AgentError(409, "A PC is already paired with this hub. Unpair it first.")
            return self.codes.new()

    def unpair(self, agent_id: int, by: str) -> bool:
        if not self.db.unpair_agent(agent_id, self._ts()):
            return False
        self.db.add_event("agent_unpaired", "PC unpaired", by, agent_id=agent_id)
        return True

    def overview(self) -> dict[str, Any]:
        pc, code = self.paired(), self.codes.current()
        return {
            "pc": pc
            and {k: pc[k] for k in ("id", "paired_at", "version", "last_checkin", "agent_clock")}
            | {"name": self.config.pc_name},
            "code": code and {"code": code.value, "expires_at": code.expires},
            "can_pair": self.settled() is None,
            "fingerprint": self.key.display or None,
            "port": self.config.agent_port,
            "problems": self.problems(),
        }

    # ---------- from the agent ----------

    def pair(self, code: str, address: str) -> tuple[int, str]:
        if self.limiter.blocked(address):
            raise AgentError(429, "Too many wrong codes. Try again later.")
        with self.codes.lock:
            result = self.codes.attempt(code)
            if result != "ok":
                self.limiter.failed(address)
                if result == "cancelled":
                    self.db.add_event(
                        "pairing_code_cancelled",
                        f"Pairing code cancelled after {CODE_WRONG_LIMIT} wrong codes. Make a new one to pair a PC.",
                    )
                raise AgentError(401, "Wrong or expired code")
            if self.settled():
                raise AgentError(409, "A PC is already paired with this hub. Unpair it first.")
            now = self._ts()
            replaced = [a for a in self.db.paired_agents() if self.db.unpair_agent(a["id"], now)]
            token = new_token()
            agent_id = self.db.add_agent(hash_token(token), now)
        note = " (replaces a pairing that never checked in)" if replaced else ""
        self.db.add_event("agent_paired", f"PC paired{note}", agent_id=agent_id)
        return agent_id, token

    def authenticate(self, token: str) -> Row | None:
        if not TOKEN_RE.fullmatch(token):
            return None
        digest, found = hash_token(token), None
        for agent in self.db.paired_agents():
            if hmac.compare_digest(agent["token_hash"], digest):
                found = agent
        return found

    def checkin(self, agent: Row, version: str, agent_clock: datetime) -> dict[str, Any]:
        now = self.clock()
        ts = int(now.timestamp())
        self.db.record_checkin(agent["id"], ts, version, int(agent_clock.timestamp()))
        commands = self.db.pending_commands(agent["id"], ts)
        return build_plan(now, self.db.get_settings(), self.config.tz_name, self.config.tz, commands)

    def report(self, agent: Row, events: list[Reported]) -> list[dict[str, str]]:
        received = self._ts()
        results = []
        for e in events:
            if e.type not in AGENT_EVENT_TYPES:
                results.append({"id": e.id, "status": "rejected"})
                continue
            claimed = int(e.time.timestamp())
            t = classify_time(claimed, received, agent["paired_at"])
            stored = self.db.add_agent_event(
                agent["id"],
                e.id,
                e.type,
                e.message,
                ts=t.ts,
                claimed_ts=claimed,
                received_ts=received,
                late=t.late,
                doubtful=t.doubtful,
            )
            results.append({"id": e.id, "status": "stored" if stored else "duplicate"})
        return results

    def ack(self, agent: Row, command_id: int, result: Literal["shown", "not_shown"]) -> bool:
        """False if this PC has no such command. "shown" logs message_sent once, as the SSH path does."""
        row, first = self.db.ack_command(agent["id"], command_id, result, self._ts())
        if row is None:
            return False
        if first and result == "shown" and row["type"] == "message":
            self.db.add_event("message_sent", row["text"], row["by"], agent_id=agent["id"])
        return True
