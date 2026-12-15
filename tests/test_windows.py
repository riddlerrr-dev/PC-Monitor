"""The allowed windows sent to the agent match evaluate(), which the hub enforces with today.

For each case, every minute near anything that changes the answer (a window edge, the end of a Block or of extra
time, a clock change) is checked, and every 61st minute in between. 61 is coprime to 60, so the samples
drift across the hour. Checking all 40,320 minutes of 28 days in every case would take too long for CI.
"""

from __future__ import annotations

import bisect
import copy
import itertools
from collections.abc import Callable
from datetime import UTC, date, datetime, timedelta
from typing import Any
from zoneinfo import ZoneInfo

import pytest

from app import db, policy

LONDON = ZoneInfo("Europe/London")
NEW_YORK = ZoneInfo("America/New_York")
NEAR = 15  # minutes either side of an edge that are all checked: an hour out at an edge shows up at once
STRIDE = 61  # minutes between samples elsewhere

# Starts that put a clock change inside the 28 days
SPANS = {
    "london-spring": (datetime(2026, 3, 14, 12, 7, tzinfo=LONDON), LONDON),  # forward 29 March
    "london-autumn": (datetime(2026, 10, 10, 19, 30, tzinfo=LONDON), LONDON),  # back 25 October
    "new-york-spring": (datetime(2026, 2, 21, 20, 45, tzinfo=NEW_YORK), NEW_YORK),  # forward 8 March
    "new-york-autumn": (datetime(2026, 10, 17, 9, 0, tzinfo=NEW_YORK), NEW_YORK),  # back 1 November
}

WINDOW = "window"


def rule(start: str, end: str, mode: str = WINDOW) -> dict[str, str]:
    return {"mode": mode, "start": start, "end": end}


def base() -> dict[str, Any]:
    return copy.deepcopy(db.DEFAULT_SETTINGS)


def one_night(day: str, start: str, end: str) -> Callable[[datetime], dict[str, Any]]:
    """The default week with one day changed. Only one edge falls in the early hours, so nothing next to it
    joins up with it and hides it."""

    def build(_: datetime) -> dict[str, Any]:
        s = base()
        s["schedule"][day] = rule(start, end)
        return s

    return build


def past_midnight(_: datetime) -> dict[str, Any]:
    """Several past-midnight windows at once, with gaps between them."""
    s = base()
    s["schedule"] |= {
        "tue": rule("00:00", "00:00", "none"),
        "wed": rule("23:00", "01:15"),
        "thu": rule("01:45", "02:30"),
        "fri": rule("22:00", "02:30"),
        "sat": rule("20:00", "01:30"),
    }
    return s


def all_day() -> dict[str, Any]:
    s = base()
    s["schedule"] |= {"sat": rule("00:00", "00:00", "all"), "sun": rule("00:00", "00:00", "all")}
    s["schedule"]["mon"] = rule("00:00", "00:00", "none")
    return s


def holiday_until(now: datetime) -> dict[str, Any]:
    s = base()
    end = (now + timedelta(days=9)).date().isoformat()
    s["holiday"] = {"enabled": True, "mode": WINDOW, "start": "10:00", "end": "01:30", "until": end}
    return s


def holiday_all_day_no_end(_: datetime) -> dict[str, Any]:
    s = base()
    s["holiday"] = {"enabled": True, "mode": "all", "start": "00:00", "end": "00:00", "until": None}
    return s


def dated_block(now: datetime) -> dict[str, Any]:
    s = one_night("sat", "20:00", "01:30")(now)
    until = datetime.combine(now.date() + timedelta(days=3), datetime.min.time(), tzinfo=now.tzinfo).replace(hour=18)
    s["block"] = {"active": True, "until": until.isoformat(), "by": "mum"}
    return s


def open_block(_: datetime) -> dict[str, Any]:
    s = base()
    s["block"] = {"active": True, "until": None, "by": "mum"}
    return s


def extension(now: datetime) -> dict[str, Any]:
    s = base()
    s["extension"] = {"from": (now - timedelta(hours=2)).isoformat(), "until": (now + timedelta(hours=7)).isoformat()}
    s["block"] = {"active": True, "until": (now - timedelta(minutes=5)).isoformat(), "by": "mum"}  # already over
    return s


# The clocks change in the early hours of a Sunday: 01:00-02:00 in London, 02:00 (forward to 03:00, or back to
# 01:00) in New York. These put a window's start or end inside those hours.
EDGE_CASES = {
    "sat-ends-01:30": one_night("sat", "20:00", "01:30"),
    "sun-starts-01:30": one_night("sun", "01:30", "03:00"),
    "sat-ends-02:30": one_night("sat", "21:00", "02:30"),
    "sun-starts-02:30": one_night("sun", "02:30", "04:00"),
}
CASES = {
    "default": lambda now: base(),
    **EDGE_CASES,
    "past-midnight": past_midnight,
    "all-day": lambda now: all_day(),
    "holiday-until": holiday_until,
    "holiday-all-day-no-end": holiday_all_day_no_end,
    "dated-block": dated_block,
    "open-block": open_block,
    "extension": extension,
}
# Every case in London; in New York, the ones with early-hours edges
RUNS = [(span, case) for span in SPANS if span.startswith("london") for case in CASES] + [
    (span, case)
    for span in SPANS
    if span.startswith("new-york")
    for case in ("default", *EDGE_CASES, "past-midnight", "all-day", "holiday-until", "dated-block")
]


def transitions(tz: ZoneInfo, start: datetime, end: datetime) -> list[datetime]:
    """The clock changes between start and end (UTC instants), found hour by hour."""
    out, t = [], start
    while t < end:
        nxt = t + timedelta(hours=1)
        if t.astimezone(tz).utcoffset() != nxt.astimezone(tz).utcoffset():
            out.append(nxt)
        t = nxt
    return out


def edges(now: datetime, settings: dict[str, Any], tz: ZoneInfo, horizon: datetime) -> list[datetime]:
    """Everything that could change the answer, worked out from the rules rather than from the windows."""
    found: list[datetime] = []
    today = now.astimezone(tz).date()
    for off in range(-1, policy.PLAN_DAYS + 2):
        d: date = today + timedelta(days=off)
        iv = policy.day_interval(d, policy.rule_for_date(d, settings)[0], tz)
        if iv:
            found += [iv[0].astimezone(UTC), iv[1].astimezone(UTC)]
    for key in ("block", "extension"):
        for field in ("from", "until"):
            when = policy.parse_dt((settings.get(key) or {}).get(field), tz)
            if when:
                found.append(when.astimezone(UTC))
    return found + transitions(tz, now.astimezone(UTC), horizon)


def instants(now: datetime, settings: dict[str, Any], tz: ZoneInfo, horizon: datetime) -> list[datetime]:
    start = now.astimezone(UTC)
    total = int((horizon - start).total_seconds() // 60)
    chosen = set(range(0, total, STRIDE))
    for e in edges(now, settings, tz, horizon):
        centre = int((e - start).total_seconds() // 60)
        chosen.update(range(max(centre - NEAR, 0), min(centre + NEAR + 1, total)))
    return [start + timedelta(minutes=m) for m in sorted(chosen)]


def inside(windows: list[policy.Window], starts: list[datetime], t: datetime) -> bool:
    i = bisect.bisect_right(starts, t) - 1
    return i >= 0 and windows[i][0] <= t < windows[i][1]


@pytest.mark.parametrize(("span", "case"), RUNS)
def test_windows_match_evaluate(span: str, case: str) -> None:
    now, tz = SPANS[span]
    settings = CASES[case](now)
    windows, horizon = policy.allowed_windows(now, settings, tz)
    assert horizon == now.astimezone(UTC) + timedelta(days=28)
    assert all(s.tzinfo is UTC and e.tzinfo is UTC and s < e for s, e in windows)
    assert all(a[1] < b[0] for a, b in itertools.pairwise(windows)), "in order, not touching"
    assert all(e <= horizon for _, e in windows)
    starts = [s for s, _ in windows]
    checked = instants(now, settings, tz, horizon)
    wrong = [
        t for t in checked if inside(windows, starts, t) != policy.evaluate(t.astimezone(tz), settings, tz)["allowed"]
    ]
    assert not wrong, f"{len(wrong)} of {len(checked)} minutes differ, first {wrong[0].isoformat()}"


def test_a_window_reaching_the_horizon_is_cut_there() -> None:
    now, tz = SPANS["london-autumn"]
    windows, horizon = policy.allowed_windows(now, holiday_all_day_no_end(now), tz)
    assert len(windows) == 1
    start, end = windows[0]
    # The window under way keeps its real start: yesterday's midnight (BST)
    assert start == datetime(2026, 10, 8, 23, 0, tzinfo=UTC)
    assert end == horizon


def test_open_ended_block_leaves_no_windows() -> None:
    now, tz = SPANS["london-spring"]
    assert policy.allowed_windows(now, open_block(now), tz)[0] == []


def test_dated_block_removes_time_up_to_its_end() -> None:
    now, tz = SPANS["london-autumn"]
    s = base()
    s["schedule"] = {k: rule("00:00", "00:00", "all") for k in s["schedule"]}  # allowed all the time
    until = now + timedelta(days=2)
    s["block"] = {"active": True, "until": until.isoformat(), "by": "mum"}
    windows, horizon = policy.allowed_windows(now, s, tz)
    assert windows == [(until.astimezone(UTC), horizon)]


def test_extension_adds_time() -> None:
    now = datetime(2026, 11, 2, 20, 30, tzinfo=LONDON)  # a Monday, allowed until 21:00
    s = base()
    s["extension"] = {"from": now.isoformat(), "until": now.replace(hour=22, minute=0).isoformat()}
    windows, _ = policy.allowed_windows(now, s, LONDON)
    assert windows[0] == (datetime(2026, 11, 2, 16, tzinfo=UTC), datetime(2026, 11, 2, 22, tzinfo=UTC))
