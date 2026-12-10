// Graph and event-log logic (app/static/timeline.js). Run with the date tests: sh tests/run_tz_tests.sh
import { test } from "node:test";
import assert from "node:assert/strict";
import { createRequire } from "node:module";

const require = createRequire(import.meta.url);
const TZ = require("../app/static/tz.js");
const TL = require("../app/static/timeline.js");
TZ.setZone("Europe/London");
const Z = (s) => +new Date(s);
const H = 36e5;
const cat = (t) => ({ warning: "enforcement", shutdown_sent: "enforcement", power_on_outside: "enforcement",
  block_on: "changes", extension: "changes", ssh_unreachable: "system", power_on: "power", power_off: "power" }[t]);
const ev = (id, ts, type, message = "") => ({ id, ts, type, message });

test("24-hour ticks land on round London hours", () => {
  const { step, ticks } = TL.ticks(Z("2026-12-08T16:30:00Z"), Z("2026-12-09T16:30:00Z"), TZ);
  assert.equal(step, 3 * H);
  assert.deepEqual(ticks.map((t) => t.label).slice(0, 4), ["18:00", "21:00", "00:00", "03:00"]);
});

test("ticks on the night the clocks go forward skip the missing hour", () => {
  const { ticks } = TL.ticks(Z("2026-03-29T00:00:00Z"), Z("2026-03-29T05:00:00Z"), TZ, 6);
  assert.deepEqual(ticks.map((t) => t.label), ["00:00", "02:00", "03:00", "04:00", "05:00", "06:00"]);
});

test("ticks on the night the clocks go back mark the repeated hour both times, evenly spaced", () => {
  const { ticks } = TL.ticks(Z("2026-10-24T23:00:00Z"), Z("2026-10-25T04:00:00Z"), TZ, 6);
  assert.deepEqual(ticks.map((t) => t.label), ["00:00", "01:00", "01:00", "02:00", "03:00", "04:00"]);
  const gaps = ticks.slice(1).map((t, i) => t.t - ticks[i].t);
  assert.ok(gaps.every((g) => g === H));  // one real hour apart, no hole in the axis
});

test("multi-day ticks fall on London midnight, including across a clock change", () => {
  const { step, ticks } = TL.ticks(Z("2026-10-20T12:00:00Z"), Z("2026-10-27T12:00:00Z"), TZ);
  assert.equal(step, 24 * H);
  assert.ok(ticks.every((t) => TZ.localInput(new Date(t.t)).endsWith("T00:00")));
  assert.equal(ticks[0].label, "21 Oct");
});

test("ranges over a day and a half are labelled with dates, however much room there is", () => {
  for (const maxTicks of [4, 8, 20]) {
    const { step, ticks } = TL.ticks(Z("2026-12-03T14:00:00Z"), Z("2026-12-10T14:00:00Z"), TZ, maxTicks);
    assert.ok(step >= 24 * H, `step ${step / H} h with room for ${maxTicks}`);
    assert.ok(ticks.length >= 2 && ticks.every((t) => /^\d+ \w{3}$/.test(t.label)), ticks.map((t) => t.label).join(","));
  }
});

test("a 10-minute zoom gets 5-minute ticks", () => {
  const { step } = TL.ticks(Z("2026-12-08T20:50:00Z"), Z("2026-12-08T21:00:00Z"), TZ);
  assert.equal(step, 5 * 6e4);
});

test("markers closer than the minimum gap merge, and split again when zoomed in", () => {
  const events = [ev(1, 1000, "shutdown_sent"), ev(2, 1060, "shutdown_sent"), ev(3, 5000, "warning")];
  const wide = (ms) => ms / 1000 / 20;  // 20 s per pixel: the first two are 3 px apart
  assert.deepEqual(TL.cluster(events, wide).map((c) => c.items.length), [2, 1]);
  const zoomed = (ms) => ms / 1000;  // 1 s per pixel: 60 px apart
  assert.deepEqual(TL.cluster(events, zoomed).map((c) => c.items.length), [1, 1, 1]);
});

test("a run of repeated shutdowns collapses into one log row", () => {
  // Newest first, like the API: 11 dry-run shutdowns 1-2 minutes apart (the screenshot)
  const mins = [59, 58, 56, 55, 53, 52, 50, 49, 47, 46, 44];
  const events = mins.map((m, i) => ev(i, Z(`2026-12-08T20:${m}:00Z`) / 1000, "shutdown_sent",
    `Shutdown sent immediately, outside allowed hours (attempt ${40 - i})`));
  const rows = TL.groupLog(events, cat);
  assert.equal(rows.length, 1);
  assert.equal(rows[0].items.length, 11);
  assert.deepEqual(TL.summarise(rows[0].items, { shutdown_sent: "Shutdown sent" }, "Enforcement"), {
    title: "Shutdown sent ×11",
    detail: "Shutdown sent immediately, outside allowed hours · attempts 30–40",
  });
});

test("turning it back on again and again groups too, with a breakdown", () => {
  const base = Z("2026-12-08T21:00:00Z") / 1000;
  const events = [];
  for (let i = 0; i < 3; i++) {
    events.push(ev(3 * i, base + i * 300, "power_on_outside"), ev(3 * i + 1, base + i * 300 + 30, "shutdown_sent"),
      ev(3 * i + 2, base + i * 300 + 90, "power_off"));
  }
  const rows = TL.groupLog(events.reverse(), cat);
  assert.equal(rows.length, 1);
  const s = TL.summarise(rows[0].items, { power_on_outside: "Turned on outside allowed time", shutdown_sent: "Shutdown sent", power_off: "Turned off" }, "Enforcement");
  assert.equal(s.title, "Enforcement ×9");
  assert.equal(s.detail, "Turned off ×3, Shutdown sent ×3, Turned on outside allowed time ×3");
});

test("short runs, long gaps and other kinds of event keep rows separate", () => {
  const t = Z("2026-12-08T20:00:00Z") / 1000;
  const two = [ev(1, t + 60, "warning"), ev(2, t, "warning")];
  assert.ok(TL.groupLog(two, cat).every((r) => !r.group));  // only two: not worth grouping
  const gapped = [ev(1, t + 1300, "shutdown_sent"), ev(2, t + 650, "shutdown_sent"), ev(3, t, "shutdown_sent")];
  assert.ok(TL.groupLog(gapped, cat).every((r) => !r.group));  // over 10 minutes apart
  const interrupted = [ev(1, t + 120, "shutdown_sent"), ev(2, t + 90, "shutdown_sent"),
    ev(3, t + 60, "block_on"), ev(4, t + 30, "shutdown_sent"), ev(5, t, "shutdown_sent")];
  assert.ok(TL.groupLog(interrupted, cat).every((r) => !r.group));  // a change in between splits the run
});

test("lanes: enforcement, changes and messages for everyone, system for admins only", () => {
  assert.deepEqual(TL.LANES.map((l) => [l.id, !!l.adminOnly]),
    [["enforcement", false], ["changes", false], ["system", true], ["messages", false]]);
});
