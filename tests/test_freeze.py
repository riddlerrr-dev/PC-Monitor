"""Issue #23: a PC that switches off mid-command must not freeze the monitor, and a stalled monitor is reported."""

import asyncio
import time
from datetime import datetime

import pytest

from app.config import Config
from app.monitor import Monitor
from app.pc import wait_for_exit
from tests.fakes import TZ, World, tick

# Short limits so the tests run quickly; the monitor's backstop is what stops waiting here.
FAST = {"ssh_command_timeout": 0.1, "pc_call_timeout": 0.3}


def timed_tick(w: World, m: Monitor) -> float:
    """Run one check and return how long it took. The hanging command is released afterwards, so
    its worker thread finishes and asyncio.run() can close."""

    async def go() -> float:
        start = time.monotonic()
        try:
            await m.tick()
        finally:
            w.release.set()
        return time.monotonic() - start

    elapsed = asyncio.run(go())
    w.release.clear()
    return elapsed


def shutdowns_sent(w: World, since: datetime) -> list[dict]:
    return [e for e in w.events_since(since) if e["type"] == "shutdown_sent"]


def test_hanging_command_gives_up_and_next_check_runs():
    start = datetime(2026, 11, 2, 23, 30, tzinfo=TZ)  # Monday, outside allowed hours
    w = World(start, **FAST)
    m = w.monitor()
    w.state["hang"] = True
    assert timed_tick(w, m) < 2  # gave up instead of waiting for ever
    assert shutdowns_sent(w, start) == []
    assert "shutdown_failed" in w.types_since(start)
    assert m.last_check == start.timestamp()  # the check still finished

    w.state["hang"] = False
    w.clock.advance(seconds=30)
    tick(m)
    assert len(shutdowns_sent(w, start)) == 1 and "/t 60 " in w.cmds[-1]


def test_timed_out_shutdown_is_retried_without_repeating_warnings():
    start = datetime(2026, 11, 2, 20, 45, 30, tzinfo=TZ)  # allowed until 21:00
    w = World(start, **FAST)
    clock, m = w.clock, w.monitor()
    for t in ("20:45:30", "20:55:30", "20:59:30"):  # the 15, 5 and 1 minute warnings
        h, mi, se = map(int, t.split(":"))
        clock.now = datetime(2026, 11, 2, h, mi, se, tzinfo=TZ)
        tick(m)
    assert w.types_since(start).count("warning") == 3

    # Windows' timer was cancelled; after the safety window the forced shutdown hangs
    clock.now = datetime(2026, 11, 2, 21, 1, 20, tzinfo=TZ)
    w.state["hang"] = True
    assert timed_tick(w, m) < 2
    assert shutdowns_sent(w, start) == []

    w.state["hang"] = False
    clock.advance(seconds=30)
    tick(m)
    assert len(shutdowns_sent(w, start)) == 1 and "/t 0 " in w.cmds[-1]
    assert w.types_since(start).count("warning") == 3


class NeverExits:
    def exit_status_ready(self) -> bool:
        return False

    def recv_exit_status(self) -> int:
        raise AssertionError("would wait for ever")


def test_ssh_wait_gives_up_at_the_deadline():
    start = time.monotonic()
    with pytest.raises(TimeoutError):
        wait_for_exit(NeverExits(), start + 0.3)
    assert time.monotonic() - start < 1


# ---------- watchdog ----------


def test_slow_but_healthy_checks_do_not_trigger_the_watchdog():
    w = World(datetime(2026, 11, 2, 18, 0, tzinfo=TZ))
    m = w.monitor()
    # Five PC calls at their full 40-second limit is 200 s, far more than 3 x 30 s polls
    assert m.stall_after >= 180 and m.stall_after > 5 * w.config.pc_call_timeout
    tick(m)
    w.clock.advance(seconds=5 * w.config.pc_call_timeout)
    asyncio.run(m.check_stalled())
    assert not m.stale() and "monitor_stalled" not in w.types_since(w.clock.now.replace(hour=0))


def test_long_poll_interval_raises_the_threshold():
    w = World(datetime(2026, 11, 2, 18, 0, tzinfo=TZ), poll_seconds=300)
    assert w.monitor().stall_after == 900


def test_stalled_monitor_alerts_once_and_again_after_recovering():
    start = datetime(2026, 11, 2, 18, 0, tzinfo=TZ)
    w = World(start)
    m = w.monitor()
    tick(m)
    w.clock.advance(seconds=m.stall_after + 1)
    assert m.stale()
    for _ in range(3):
        asyncio.run(m.check_stalled())
        w.clock.advance(seconds=30)
    assert w.types_since(start).count("monitor_stalled") == 1

    tick(m)  # checks finish again
    asyncio.run(m.check_stalled())
    assert not m.stale()
    w.clock.advance(seconds=m.stall_after + 1)
    asyncio.run(m.check_stalled())
    assert w.types_since(start).count("monitor_stalled") == 2


def test_default_time_limits_nest():
    c = Config()
    assert c.pc_call_timeout > c.ssh_command_timeout  # the backstop only acts if WindowsPC's own limit fails
