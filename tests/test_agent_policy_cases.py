"""Shared test cases for the Windows agent's window lookup (issue #17).

The agent follows the hub's list of allowed windows, and once that list runs out (its horizon), it repeats the weekly
backup in the plan. That backup is the only copy of the rules outside `policy.py`, so it is tested against it: this file
writes cases from the real hub code (`agents.build_plan` for the plan, `policy.evaluate` for the answers), and the
agent's tests (`AllowedTimesTests.cs`) check their answers against them. This test fails if the file is out of date;
after a deliberate change, update it with:

    UPDATE_POLICY_CASES=1 uv run pytest tests/test_agent_policy_cases.py

Each probe is [time, allowed, reason, deadline]: reason is "allowed", "blocked" or "outside_hours", and the deadline
(the end of the allowed time) is null when not allowed, or when it is more than 7 days away (no warnings are due).
"""

from __future__ import annotations

import copy
import json
import os
from dataclasses import dataclass, field
from datetime import UTC, datetime, timedelta
from pathlib import Path
from typing import Any
from zoneinfo import ZoneInfo

from app import agents, policy
from app.db import DEFAULT_SETTINGS

FIXTURE = Path(__file__).resolve().parent.parent / "agent/tests/PCMonitor.Agent.Tests/fixtures/policy-cases.json"
FAR = timedelta(days=7)  # a deadline further away than this is given as null, by both sides
STEP = timedelta(hours=1)

Settings = dict[str, Any]
Probe = list[Any]


def utc(text: str) -> datetime:
    return datetime.fromisoformat(text.replace("Z", "+00:00"))


@dataclass
class Scenario:
    name: str
    about: str
    tz_name: str
    hub_time: str  # UTC
    schedule: dict[str, Any] = field(default_factory=dict)  # day -> rule, over the default schedule
    holiday: dict[str, Any] | None = None
    block: dict[str, Any] | None = None
    # Extra ranges to probe (UTC), besides the first day and the 9 days from the day before the horizon
    ranges: list[tuple[str, str]] = field(default_factory=list)

    @property
    def tz(self) -> ZoneInfo:
        return ZoneInfo(self.tz_name)

    def settings(self) -> Settings:
        s = copy.deepcopy(DEFAULT_SETTINGS)
        s["schedule"].update(self.schedule)
        if self.holiday is not None:
            s["holiday"] = self.holiday
        if self.block is not None:
            s["block"] = self.block | {"by": "alex"}
        return s


def window(start: str, end: str) -> dict[str, str]:
    return {"mode": "window", "start": start, "end": end}


ALL = {"mode": "all", "start": "00:00", "end": "00:00"}
NONE = {"mode": "none", "start": "00:00", "end": "00:00"}

SCENARIOS = [
    Scenario(
        "school-week",
        "Past-midnight windows, and the join at the horizon: it falls inside Tuesday's 16:00-21:00",
        "Europe/London",
        "2026-12-15T17:00:00Z",
        schedule={"fri": window("16:00", "23:30"), "sat": window("09:00", "01:00"), "sun": window("10:00", "20:00")},
    ),
    Scenario(
        "all-and-none",
        "Whole days and days off: consecutive whole days merge across midnight, and into the plan at the horizon",
        "Europe/London",
        "2027-01-11T09:00:00Z",  # Monday; the horizon is Monday 8 February, inside a whole day
        schedule={"mon": ALL, "tue": ALL, "wed": NONE, "thu": window("22:00", "02:00"), "sat": ALL, "sun": NONE},
    ),
    Scenario(
        "spring-forward-london",
        "Clocks go forward on 28 March 2027 (01:00 becomes 02:00): windows ending and starting in the skipped hour",
        "Europe/London",
        "2027-02-24T12:00:00Z",
        schedule={"sat": window("22:00", "01:30"), "sun": window("01:30", "03:00")},
        ranges=[("2027-03-26T00:00:00Z", "2027-03-31T00:00:00Z")],
    ),
    Scenario(
        "autumn-back-london",
        "Clocks go back on 31 October 2027 (01:00-02:00 happens twice): windows in the repeated hour",
        "Europe/London",
        "2027-09-28T12:00:00Z",
        schedule={"sat": window("23:00", "01:15"), "sun": window("01:30", "02:30")},
        ranges=[("2027-10-29T00:00:00Z", "2027-11-03T00:00:00Z")],
    ),
    Scenario(
        "spring-forward-new-york",
        "Another time zone and date: clocks go forward on 14 March 2027 at 02:00",
        "America/New_York",
        "2027-02-10T20:00:00Z",
        schedule={"sat": window("22:00", "02:30"), "sun": window("02:15", "04:00")},
        ranges=[("2027-03-12T00:00:00Z", "2027-03-17T00:00:00Z")],
    ),
    Scenario(
        "holiday-until",
        "Holiday mode with an end date three days after the horizon",
        "Europe/London",
        "2026-12-15T17:00:00Z",
        holiday={"enabled": True, "mode": "window", "start": "10:00", "end": "23:00", "until": "2027-01-15"},
    ),
    Scenario(
        "holiday-all-no-end",
        "Holiday mode all day with no end date: no deadline anywhere, so nothing happens at the horizon",
        "Europe/London",
        "2026-12-15T17:00:00Z",
        holiday={"enabled": True, "mode": "all", "start": "00:00", "end": "00:00", "until": None},
    ),
    Scenario(
        "block-dated-short",
        "A Block until tomorrow 13:00 UTC: in the plan's windows already",
        "Europe/London",
        "2026-12-15T17:00:00Z",
        block={"active": True, "until": "2026-12-16T13:00:00+00:00"},
    ),
    Scenario(
        "block-dated-past-horizon",
        "A Block that ends two days after the horizon: the backup must keep it until then",
        "Europe/London",
        "2026-12-15T17:00:00Z",
        block={"active": True, "until": "2027-01-14T18:00:00+00:00"},
    ),
    Scenario(
        "block-open-ended",
        "A Block with no end: nothing is allowed, before or after the horizon, until the hub is reached",
        "Europe/London",
        "2026-12-15T17:00:00Z",
        block={"active": True, "until": None},
    ),
]


def probe(t: datetime, settings: Settings, tz: ZoneInfo) -> Probe:
    d = policy.evaluate(t.astimezone(tz), settings, tz)
    reason = "allowed" if d["allowed"] else d["reason"]
    deadline = d["deadline"]
    if deadline is not None and deadline - t > FAR:
        deadline = None
    return [agents.iso(t), d["allowed"], reason, agents.iso(deadline) if deadline else None]


def probe_times(s: Scenario, settings: Settings, horizon: datetime) -> list[datetime]:
    hub_time = utc(s.hub_time)
    ranges = [(hub_time, hub_time + timedelta(days=1)), (horizon - timedelta(days=1), horizon + timedelta(days=9))]
    ranges += [(utc(a), utc(b)) for a, b in s.ranges]
    times: set[datetime] = set()
    for start, end in ranges:
        t = start
        while t < end:
            times.add(t)
            t += STEP
        # Every start and end of allowed time in the range, and a second either side of it
        for a, b, _ in policy.allowed_intervals(start.astimezone(s.tz), settings, s.tz, days_ahead=12):
            for edge in (a.astimezone(UTC), b.astimezone(UTC)):
                if start <= edge <= end:
                    times.update({edge - timedelta(seconds=1), edge, edge + timedelta(seconds=1)})
    times.update({horizon - timedelta(seconds=1), horizon, horizon + timedelta(seconds=1)})
    if s.block and s.block.get("until"):
        until = utc(s.block["until"])
        times.update({until - timedelta(seconds=1), until, until + timedelta(seconds=1)})
    return sorted(t for t in times if t >= hub_time)


def build_cases() -> dict[str, Any]:
    cases = []
    for s in SCENARIOS:
        settings = s.settings()
        now = utc(s.hub_time).astimezone(s.tz)
        plan = agents.build_plan(now, settings, s.tz_name, s.tz, [])
        horizon = utc(plan["horizon"])
        probes = [probe(t, settings, s.tz) for t in probe_times(s, settings, horizon)]
        cases.append({"name": s.name, "about": s.about, "plan": plan, "probes": probes})
    return {
        "about": "Generated by tests/test_agent_policy_cases.py from the hub's policy.py; don't edit by hand. "
        "Each probe is [time, allowed, reason, deadline]; a deadline more than 7 days away is null.",
        "cases": cases,
    }


def render(cases: dict[str, Any]) -> str:
    """One probe per line, so a change shows up clearly in a diff."""
    lines = ["{", f'  "about": {json.dumps(cases["about"])},', '  "cases": [']
    for i, c in enumerate(cases["cases"]):
        lines.append("    {")
        lines.append(f'      "name": {json.dumps(c["name"])},')
        lines.append(f'      "about": {json.dumps(c["about"])},')
        lines.append(f'      "plan": {json.dumps(c["plan"])},')
        lines.append('      "probes": [')
        probes = [f"        {json.dumps(p)}" for p in c["probes"]]
        lines.append(",\n".join(probes))
        lines.append("      ]")
        lines.append("    }" + ("," if i < len(cases["cases"]) - 1 else ""))
    lines += ["  ]", "}", ""]
    return "\n".join(lines)


def test_the_shared_policy_cases_are_up_to_date() -> None:
    text = render(build_cases())
    if os.environ.get("UPDATE_POLICY_CASES") == "1":
        FIXTURE.write_text(text, encoding="utf-8", newline="\n")
    name = Path(__file__).name
    assert FIXTURE.exists(), f"{FIXTURE} is missing. Run: UPDATE_POLICY_CASES=1 uv run pytest tests/{name}"
    assert FIXTURE.read_text(encoding="utf-8") == text, (
        "The agent's policy cases are out of date with the hub. If the change is deliberate, run: "
        f"UPDATE_POLICY_CASES=1 uv run pytest tests/{name}"
    )


def by_name() -> dict[str, dict[str, Any]]:
    return {c["name"]: c for c in build_cases()["cases"]}


def test_the_cases_cover_what_the_agent_must_get_right() -> None:
    cases = by_name()

    # The join: just before the horizon, the deadline is the end of the backup's window, not the horizon itself.
    school = cases["school-week"]
    horizon = school["plan"]["horizon"]
    assert school["plan"]["windows"][-1]["end"] == horizon  # the last window was cut at the horizon
    before = next(p for p in school["probes"] if utc(p[0]) == utc(horizon) - timedelta(seconds=1))
    assert before[1] is True and utc(before[3]) > utc(horizon)

    # Holiday all day with no end: allowed everywhere, with no deadline within a week.
    assert all(p[1] and p[3] is None for p in cases["holiday-all-no-end"]["probes"])

    # An open-ended Block: blocked everywhere, before and after the horizon.
    assert all(not p[1] and p[2] == "blocked" for p in cases["block-open-ended"]["probes"])

    # A dated Block past the horizon is still blocking after the horizon, and ends on time.
    past = cases["block-dated-past-horizon"]
    until = utc(past["plan"]["backup"]["block"]["until"])
    assert utc(past["plan"]["horizon"]) < until
    assert all(p[2] == "blocked" for p in past["probes"] if utc(p[0]) < until)
    assert any(p[1] for p in past["probes"] if utc(p[0]) >= until)

    # Holiday mode stops after its end date (local), which is after the horizon.
    holiday = cases["holiday-until"]
    at = {p[0]: p for p in holiday["probes"]}
    assert at["2027-01-15T10:00:00Z"][1] is True  # Friday, the last day: the holiday's 10:00-23:00
    assert at["2027-01-18T10:00:00Z"][1] is False  # the Monday after: back to the school day's 16:00-21:00

    # The clock changes are after the horizon, so the agent's own time-zone work is what's tested.
    for name, change in (
        ("spring-forward-london", "2027-03-28T01:00:00Z"),
        ("autumn-back-london", "2027-10-31T01:00:00Z"),
        ("spring-forward-new-york", "2027-03-14T07:00:00Z"),
    ):
        assert utc(cases[name]["plan"]["horizon"]) < utc(change), name
