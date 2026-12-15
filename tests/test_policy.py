import copy
from datetime import UTC, datetime
from zoneinfo import ZoneInfo

from app import db, policy

TZ = ZoneInfo("Europe/London")


def settings(**over):
    s = copy.deepcopy(db.DEFAULT_SETTINGS)
    s.update(over)
    return s


def at(y, mo, d, h, mi=0):
    return datetime(2026, mo, d, h, mi, tzinfo=TZ) if y is None else datetime(y, mo, d, h, mi, tzinfo=TZ)


# 2026-11-02 is a Monday
def test_inside_window():
    r = policy.evaluate(at(None, 11, 2, 18), settings(), TZ)
    assert r["allowed"] and r["deadline"] == at(None, 11, 2, 21)


def test_outside_window_next_allowed():
    r = policy.evaluate(at(None, 11, 2, 22), settings(), TZ)
    assert not r["allowed"] and r["next_allowed"] == at(None, 11, 3, 16)


def test_window_past_midnight():
    s = settings()
    s["schedule"]["fri"] = {"mode": "window", "start": "16:00", "end": "01:00"}
    r = policy.evaluate(at(None, 11, 7, 0, 30), s, TZ)  # Saturday 00:30
    assert r["allowed"] and r["deadline"] == at(None, 11, 7, 1)


def test_none_and_all_day():
    s = settings()
    s["schedule"]["mon"] = {"mode": "none", "start": "00:00", "end": "00:00"}
    assert not policy.evaluate(at(None, 11, 2, 18), s, TZ)["allowed"]
    s["schedule"]["mon"] = {"mode": "all", "start": "00:00", "end": "00:00"}
    r = policy.evaluate(at(None, 11, 2, 3), s, TZ)
    assert r["allowed"] and r["deadline"] == at(None, 11, 3, 0)


def test_holiday_overrides_and_expires():
    s = settings(holiday={"enabled": True, "mode": "window", "start": "09:00", "end": "23:00", "until": "2026-11-03"})
    assert policy.evaluate(at(None, 11, 2, 22), s, TZ)["allowed"]  # holiday hours
    assert policy.evaluate(at(None, 11, 3, 10), s, TZ)["allowed"]  # last holiday day
    assert not policy.evaluate(at(None, 11, 4, 10), s, TZ)["allowed"]  # back to normal Wed


def test_block_beats_everything():
    s = settings(block={"active": True, "until": None, "by": "x"})
    r = policy.evaluate(at(None, 11, 2, 18), s, TZ)
    assert not r["allowed"] and r["reason"] == "blocked"


def test_block_until_expires():
    s = settings(block={"active": True, "until": at(None, 11, 2, 17).isoformat(), "by": "x"})
    assert policy.evaluate(at(None, 11, 2, 18), s, TZ)["allowed"]


def test_extension_extends_deadline():
    now = at(None, 11, 2, 20, 50)
    s = settings(extension={"from": now.isoformat(), "until": at(None, 11, 2, 21, 30).isoformat(), "by": "x"})
    r = policy.evaluate(now, s, TZ)
    assert r["allowed"] and r["deadline"] == at(None, 11, 2, 21, 30)
    # also allows the PC on outside hours
    r2 = policy.evaluate(at(None, 11, 2, 21, 10), s, TZ)
    assert r2["allowed"] and r2["source"] == "extension"


def test_dst_change_day():
    # Clocks go back 2026-10-25; schedule still ends at 21:00 local
    r = policy.evaluate(at(None, 10, 25, 20), settings(), TZ)
    assert r["deadline"] == at(None, 10, 25, 21)


# ---------- the clock changes, judged by the real instant ----------
# In 2026 London's clocks go forward at 01:00 GMT on Sunday 29 March (01:00-02:00 never happens) and back at
# 02:00 BST on Sunday 25 October (01:00-02:00 happens twice). Two times on the same ZoneInfo compare by wall
# clock in Python, so evaluate() must compare instants for these to come out right.


def utc(mo, d, h, mi=0):
    return datetime(2026, mo, d, h, mi, tzinfo=UTC)


def local(mo, d, h, mi=0, fold=0):
    return datetime(2026, mo, d, h, mi, fold=fold, tzinfo=TZ)


def rules(**days):
    s = settings()
    for k in ("mon", "tue", "wed", "thu", "fri", "sat", "sun"):
        s["schedule"][k] = {"mode": "none", "start": "00:00", "end": "00:00"}
    for k, (a, b) in days.items():
        s["schedule"][k] = (
            {"mode": "all", "start": "00:00", "end": "00:00"}
            if a == "all"
            else {"mode": "window", "start": a, "end": b}
        )
    return s


def test_window_ending_in_the_repeated_hour():
    # Saturday 20:00 to 01:30 ends at the first 01:30 (BST), which is 00:30 UTC
    s = rules(sat=("20:00", "01:30"))
    first = policy.evaluate(local(10, 25, 1, 15, fold=0), s, TZ)
    assert first["allowed"] and first["deadline"].astimezone(UTC) == utc(10, 25, 0, 30)
    # The second 01:15 (GMT) is an hour later: the window is over
    second = policy.evaluate(local(10, 25, 1, 15, fold=1), s, TZ)
    assert not second["allowed"]


def test_window_starting_in_the_repeated_hour():
    # Sunday 01:30 to 03:00 starts at the first 01:30 (00:30 UTC) and ends at 03:00 GMT
    s = rules(sun=("01:30", "03:00"))
    before = policy.evaluate(local(10, 25, 1, 10, fold=0), s, TZ)
    assert not before["allowed"] and before["next_allowed"].astimezone(UTC) == utc(10, 25, 0, 30)
    inside = policy.evaluate(local(10, 25, 1, 10, fold=1), s, TZ)  # 01:10 UTC: after the start
    assert inside["allowed"] and inside["deadline"].astimezone(UTC) == utc(10, 25, 3)


def test_window_ending_in_the_skipped_hour():
    # 01:30 doesn't exist on 29 March; it's read as 01:30 GMT, the same instant as 02:30 BST
    s = rules(sat=("20:00", "01:30"))
    r = policy.evaluate(local(3, 29, 2, 15), s, TZ)  # 01:15 UTC
    assert r["allowed"] and r["deadline"].astimezone(UTC) == utc(3, 29, 1, 30)
    assert not policy.evaluate(local(3, 29, 2, 45), s, TZ)["allowed"]  # 01:45 UTC


def test_past_midnight_window_over_each_change():
    s = rules(sat=("22:00", "03:00"))
    autumn = policy.evaluate(local(10, 24, 23), s, TZ)  # 22:00 UTC; ends 03:00 GMT, 5 hours later
    assert autumn["deadline"].astimezone(UTC) == utc(10, 25, 3)
    spring = policy.evaluate(local(3, 28, 23), s, TZ)  # 23:00 UTC; ends 03:00 BST: 3 hours
    assert spring["deadline"].astimezone(UTC) == utc(3, 29, 2)


def test_all_day_on_each_change_day():
    s = rules(sun=("all", ""))
    # 25 October lasts 25 hours: from 23:00 UTC on the 24th to midnight UTC on the 26th
    autumn = policy.evaluate(local(10, 25, 1, 30, fold=1), s, TZ)
    assert autumn["allowed"] and autumn["deadline"].astimezone(UTC) == utc(10, 26, 0)
    assert policy.evaluate(local(10, 24, 23, 30), s, TZ)["next_allowed"].astimezone(UTC) == utc(10, 24, 23)
    # 29 March lasts 23 hours: from midnight UTC to 23:00 UTC
    spring = policy.evaluate(local(3, 29, 23, 30), s, TZ)  # 22:30 UTC
    assert spring["allowed"] and spring["deadline"].astimezone(UTC) == utc(3, 29, 23)
    assert not policy.evaluate(local(3, 30, 0, 30), s, TZ)["allowed"]
