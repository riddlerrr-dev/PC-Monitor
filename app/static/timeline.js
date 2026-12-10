"use strict";
/* Logic behind the power-history graph and the event log: axis ticks, grouping markers that
   sit close together, and collapsing runs of events in the log. Plain functions with no DOM,
   kept apart from app.js so tests/timeline.test.mjs can check them (clock changes included). */
var PCTL = (function () {
  const MIN = 60e3, HOUR = 60 * MIN, DAY = 24 * HOUR;

  // Rows in the event strip. "power" events have no row: the power chart already shows on and off.
  const LANES = [
    { id: "enforcement", label: "Enforcement" },
    { id: "changes", label: "Changes" },
    { id: "system", label: "System", adminOnly: true },
    { id: "messages", label: "Messages" },
  ];

  // ---------- axis ticks ----------

  const STEPS = [5 * MIN, 10 * MIN, 15 * MIN, 30 * MIN, HOUR, 2 * HOUR, 3 * HOUR, 6 * HOUR, 12 * HOUR,
    DAY, 2 * DAY, 7 * DAY, 14 * DAY, 28 * DAY];

  // Ticks on round wall-clock times in the server's zone (e.g. every 2 hours on the hour), so they
  // stay on 00:00, 02:00... across a clock change. `tz` is PCTZ (tz.js).
  function ticks(start, end, tz, maxTicks = 8) {
    const span = end - start;
    // Over about a day and a half, label whole days only: "00:00, 12:00, 00:00" would hide the dates
    const minStep = span > 1.5 * DAY ? DAY : 0;
    const step = STEPS.find((s) => s >= minStep && span / s <= maxTicks) || STEPS[STEPS.length - 1];
    const wallStart = start + tz.offset(start);
    const wallEnd = end + tz.offset(end);
    const times = [];
    for (let w = Math.ceil(wallStart / step) * step; w <= wallEnd; w += step) {
      // Every real moment whose clock reads w: none when the clocks skip it (going forward),
      // two when they show it twice (going back), so the repeated hour gets ticks both times.
      const offsets = new Set([tz.offset(w - DAY / 2), tz.offset(w + DAY / 2)]);
      for (const o of offsets) {
        const t = w - o;
        if (t >= start && t <= end && t + tz.offset(t) === w) times.push(t);
      }
    }
    const label = (t) => (step < DAY ? tz.fmtTime(new Date(t)) : tz.fmt({ day: "numeric", month: "short" }).format(new Date(t)));
    const sorted = [...new Set(times)].sort((a, b) => a - b);
    return { step, ticks: sorted.map((t) => ({ t, label: label(t) })) };
  }

  // ---------- markers ----------

  // Group one row's events into clusters wherever neighbours would be drawn less than `minGap`
  // pixels apart. `xOf(ms)` maps a time to a pixel. Zooming in spreads them out, so clusters split.
  function cluster(events, xOf, minGap = 14) {
    const sorted = [...events].sort((a, b) => a.ts - b.ts || a.id - b.id);
    const out = [];
    for (const e of sorted) {
      const last = out[out.length - 1];
      const x = xOf(e.ts * 1000);
      if (last && x - last.x1 < minGap) {
        last.items.push(e);
        last.x1 = x;
      } else {
        out.push({ items: [e], x0: x, x1: x });
      }
    }
    return out;
  }

  // ---------- event log ----------

  // Back-to-back events about the same thing collapse into one expandable row: same category
  // (on/off counts as enforcement, as it's part of the same story), each within `gap` seconds of
  // the last, with nothing from another category in between, and at least `minSize` of them.
  function groupLog(events, categoryOf, { gap = 600, minSize = 3 } = {}) {
    const key = (e) => (categoryOf(e.type) === "power" ? "enforcement" : categoryOf(e.type));
    const runs = [];
    for (const e of events) {
      const run = runs[runs.length - 1];
      const prev = run && run[run.length - 1];
      if (prev && key(prev) === key(e) && Math.abs(prev.ts - e.ts) <= gap) run.push(e);
      else runs.push([e]);
    }
    const out = [];
    for (const run of runs) {
      if (run.length >= minSize) out.push({ group: true, key: key(run[0]), items: run });
      else for (const e of run) out.push({ group: false, event: e });
    }
    return out;
  }

  const ATTEMPT = /\s*\(attempt (\d+)\)$/;

  // Headline and detail for a group (or cluster) of events.
  //   one type:   "Shutdown sent ×11" / "Shutdown sent immediately, outside allowed hours · attempts 30–40"
  //   mixed:      "Enforcement ×6"    / "Shutdown sent ×4, Turned on outside allowed time ×2"
  function summarise(items, labels, laneLabel) {
    const label = (t) => labels[t] || t;
    const counts = new Map();
    for (const e of items) counts.set(e.type, (counts.get(e.type) || 0) + 1);
    if (counts.size === 1) {
      const type = items[0].type;
      const plain = new Set(items.map((e) => (e.message || "").replace(ATTEMPT, "")));
      const attempts = items.map((e) => (e.message || "").match(ATTEMPT)).filter(Boolean).map((m) => +m[1]);
      let detail = plain.size === 1 ? [...plain][0] : "";
      if (attempts.length) {
        const lo = Math.min(...attempts), hi = Math.max(...attempts);
        detail += (detail ? " · " : "") + (lo === hi ? `attempt ${lo}` : `attempts ${lo}–${hi}`);
      }
      return { title: `${label(type)} ×${items.length}`, detail };
    }
    const parts = [...counts].sort((a, b) => b[1] - a[1]).map(([t, n]) => `${label(t)} ×${n}`);
    return { title: `${laneLabel} ×${items.length}`, detail: parts.join(", ") };
  }

  return { LANES, ticks, cluster, groupLog, summarise };
})();
if (typeof module !== "undefined") module.exports = PCTL;
