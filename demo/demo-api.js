"use strict";
/* Pretend PC Monitor server for the GitHub Pages demo.

   GitHub Pages only serves static files, so this script answers the page's /api/... requests itself,
   in the browser, with made-up data: about 90 days of evenings on a "Gaming PC". The front end is the
   real one (app.js, tz.js, timeline.js), unchanged. Changes made in the demo live in memory and reset
   when the page is reloaded. scripts/build_demo.py puts this file into the published site. */
(function () {
  // Labels and categories must match app/db.py (tests/test_demo.py checks they do).
  const EVENT_TYPES = /*EVENT_TYPES*/{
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
    "clock_wrong": "PC clock was wrong"
  }/*END*/;
  const EVENT_CATEGORIES = /*EVENT_CATEGORIES*/{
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
    "power_off": "power"
  }/*END*/;
  const SYSTEM = new Set(Object.keys(EVENT_CATEGORIES).filter((t) => EVENT_CATEGORIES[t] === "system"));
  const DAYS = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];  // JavaScript's getUTCDay() order
  const TZNAME = "Europe/London";
  const POLL = 30;
  PCTZ.setZone(TZNAME);

  const nowS = () => Math.floor(Date.now() / 1000);
  const hm = (s) => s.split(":").map(Number);
  const isoDay = (back) => {
    const [y, m, d] = PCTZ.dayKey(new Date()).split("-").map(Number);
    return new Date(Date.UTC(y, m - 1, d - back)).toISOString().slice(0, 10);
  };
  const dayName = (iso) => DAYS[new Date(iso + "T12:00:00Z").getUTCDay()];
  const at = (iso, h, m = 0, s = 0) => PCTZ.dayRange(iso)[0] / 1000 + h * 3600 + m * 60 + s;  // local time on a day
  const clock = (t) => PCTZ.fmtTime(new Date(t * 1000));

  // Repeatable randomness, so everyone sees the same demo
  let seed = 20261209;
  const rand = () => {
    seed = (seed + 0x6d2b79f5) | 0;
    let t = Math.imul(seed ^ (seed >>> 15), 1 | seed);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
  const between = (a, b) => a + Math.floor(rand() * (b - a + 1));

  // ---------- state ----------
  const db = {
    settings: {
      schedule: {
        mon: { mode: "window", start: "16:00", end: "21:00" }, tue: { mode: "window", start: "16:00", end: "21:00" },
        wed: { mode: "window", start: "16:00", end: "21:00" }, thu: { mode: "window", start: "16:00", end: "21:00" },
        fri: { mode: "window", start: "16:00", end: "22:30" }, sat: { mode: "window", start: "09:00", end: "22:30" },
        sun: { mode: "window", start: "09:00", end: "21:00" },
      },
      holiday: { enabled: false, mode: "window", start: "09:00", end: "23:00", until: null },
      block: { active: false, until: null, by: null },
      extension: { from: null, until: null, by: null },
      warnings: [15, 5, 1],
      grace_seconds: 60,
      enforcement_enabled: true,
      notify: { ntfy_url: "", ntfy_token: "", events: ["power_on_outside", "ssh_unreachable", "shutdown_failed", "monitor_stalled"] },
    },
    users: [
      { id: 1, username: "alex", is_admin: 1, created_at: nowS() - 90 * 86400 },
      { id: 2, username: "mum", is_admin: 0, created_at: nowS() - 89 * 86400 },
      { id: 3, username: "dad", is_admin: 0, created_at: nowS() - 89 * 86400 },
    ],
    nextUserId: 4,
    events: [],
    nextEventId: 1,
    spans: [],  // [start, end, "on" | "on_no_ssh" | "unknown"], in seconds; everything else is "off"
    me: 1,      // signed-in user id, or null when signed out
    live: { onSince: null, offAt: null },  // the PC right now
    // The paired PC (app/agents.py). A code made in the demo is "used" by a pretend PC a few seconds later.
    agent: { pc: { id: 1, paired_at: nowS() - 20 * 86400, version: "0.1.0", checkedIn: true }, code: null, nextId: 2 },
  };
  const addEvent = (ts, type, message, user = null) => db.events.push({ id: db.nextEventId++, ts: Math.round(ts), type, message, user });
  const user = () => db.users.find((u) => u.id === db.me) || null;

  // ---------- made-up history ----------
  function generate() {
    const start90 = at(isoDay(90), 0);
    const now = nowS();
    for (let back = 90; back >= 0; back--) {
      const iso = isoDay(back);
      const rule = db.settings.schedule[dayName(iso)];
      const [sh, sm] = hm(rule.start), [eh, em] = hm(rule.end);
      let end = at(iso, eh, em);
      if (rand() < 0.12 && back > 0) continue;  // some days the PC isn't used
      const weekend = sh < 12;
      const on = at(iso, weekend ? between(10, 13) : sh, between(0, 50));
      if (back === 5) {  // dad gave 30 minutes extra
        addEvent(end - 25 * 60, "extension", `Allowed until ${clock(end + 1800)}`, "dad");
        end += 1800;
      }
      if (back === 0) {  // today: on now if we're inside its session, else off
        if (now < on) break;
        if (now < end) {
          addEvent(on, "power_on", "PC turned on");
          db.live.onSince = on;
          break;
        }
      }
      const off = end + between(5, 40);
      addEvent(on, "power_on", "PC turned on");
      for (const w of [15, 5, 1]) {
        addEvent(end - w * 60, "warning", `${w} minute${w > 1 ? "s" : ""} warning sent (shutdown at ${clock(end)})`);
      }
      if (back === 3) {  // SSH was switched off for a few minutes
        db.spans.push([on, end - 3600, "on"], [end - 3600, end - 3000, "on_no_ssh"], [end - 3000, off, "on"]);
        addEvent(end - 3480, "ssh_unreachable", "PC is on the network but SSH isn't answering, so it can't be shut down. SSH may have been stopped or blocked.");
        addEvent(end - 3000, "ssh_restored", "SSH is responding again");
      } else {
        db.spans.push([on, off, "on"]);
      }
      addEvent(off, "power_off", "PC turned off");
      // Sometimes it gets switched back on after bedtime, and shut down again
      const tries = back === 1 ? 4 : rand() < 0.35 ? between(1, 2) : 0;
      let t = off + between(8, 25) * 60;
      for (let i = 0; i < tries; i++) {
        const dur = between(65, 120);
        addEvent(t, "power_on_outside", `PC turned on outside allowed hours (${clock(t)})`);
        addEvent(t + 30, "shutdown_sent", i === 0 ? "Shutdown sent in 60s, outside allowed hours" : `Shutdown sent immediately, outside allowed hours (attempt ${i + 1})`);
        db.spans.push([t, t + dur, "on"]);
        addEvent(t + dur, "power_off", "PC turned off");
        t += dur + between(3, 7) * 60;
      }
    }
    // Things people changed
    const y3 = isoDay(3), y2 = isoDay(2);
    addEvent(at(y3, 21, 32), "block_on", "Blocked until " + PCTZ.fmt({ weekday: "short" }).format(new Date(at(y2, 7) * 1000)) + " 07:00", "mum");
    addEvent(at(y2, 7), "block_off", "Block ended (time reached)");
    addEvent(at(isoDay(9), 18, 4), "schedule_changed", "Daily schedule updated", "alex");
    addEvent(at(isoDay(45), 10, 12), "holiday_on", `Holiday mode on until ${isoDay(38)}`, "alex");
    addEvent(at(isoDay(37), 0, 0, 30), "holiday_off", "Holiday mode ended (end date passed)");
    addEvent(at(isoDay(20), 19, 15), "settings_changed", "Warning settings updated", "alex");
    addEvent(at(isoDay(1), 18, 30), "message_sent", "Dinner's ready! Come down please", "mum");
    addEvent(at(isoDay(1), 20, 52), "message_sent", "Bedtime soon, save your game!", "dad");
    addEvent(at(isoDay(2), 18, 45), "message_sent", "Dinner in 10 minutes", "mum");
    addEvent(at(isoDay(6), 17, 20), "message_sent", "Homework first please", "mum");
    addEvent(at(isoDay(0), 17, 30), "message_sent", "Dinner's ready!", "mum");
    // The server was off for a few hours one night
    const y4 = isoDay(4);
    db.spans.push([at(y4, 1), at(y4, 6), "unknown"]);
    addEvent(at(y4, 6), "server_updated", "Updated from 8e03a98 to adf38f6");
    addEvent(at(y4, 6), "monitor_started", "Monitoring started. PC is off");
    db.spans.push([start90 - 365 * 86400, start90, "unknown"]);  // before the monitor existed
    // Nothing from the future: today's made-up evening stops at the current time
    db.events = db.events.filter((e) => e.ts <= now);
    db.spans = db.spans.filter((sp) => sp[0] < now).map(([a, b, st]) => [a, Math.min(b, now), st]);
    db.spans.sort((a, b) => a[0] - b[0]);
    db.events.sort((a, b) => a.ts - b.ts || a.id - b.id);
  }

  // ---------- the rules (a cut-down copy of app/policy.py) ----------
  function ruleFor(iso) {
    const h = db.settings.holiday;
    if (h.enabled && (!h.until || iso <= h.until)) return h;
    return db.settings.schedule[dayName(iso)];
  }
  function windowOf(iso) {
    const rule = ruleFor(iso);
    if (rule.mode === "none") return null;
    if (rule.mode === "all") return [at(iso, 0), PCTZ.dayRange(iso)[1] / 1000];
    const [sh, sm] = hm(rule.start), [eh, em] = hm(rule.end);
    const s = at(iso, sh, sm);
    let e = at(iso, eh, em);
    if (e <= s) e += 86400;  // runs past midnight
    return [s, e];
  }
  function evaluate(t) {
    const s = db.settings, b = s.block;
    const blockUntil = b.until ? Date.parse(b.until) / 1000 : null;
    if (b.active && (!blockUntil || t < blockUntil)) return { allowed: false, reason: "blocked", next: blockUntil };
    const windows = [-1, 0, 1, 2].map((d) => windowOf(isoDay(-d))).filter(Boolean);
    const ext = s.extension.until ? Date.parse(s.extension.until) / 1000 : null;
    if (ext && ext > t) windows.push([t, ext]);
    windows.sort((a, c) => a[0] - c[0]);
    let cur = null;
    for (const [a, e] of windows) {
      if (cur && a <= cur[1]) cur[1] = Math.max(cur[1], e);
      else if (a <= t && t < e) cur = [a, e];
    }
    if (cur) return { allowed: true, reason: ext && cur[1] === ext ? "extension" : "schedule", deadline: cur[1] };
    const next = windows.map((w) => w[0]).filter((a) => a > t).sort((a, c) => a - c)[0] || null;
    return { allowed: false, reason: "outside_hours", next };
  }
  const when = (t, now) => (PCTZ.dayKey(new Date(t * 1000)) === PCTZ.dayKey(new Date(now * 1000)) ? clock(t) : PCTZ.fmtWhen(new Date(t * 1000)));
  function describe(r, now) {
    if (r.reason === "blocked") return r.next ? `Blocked until ${when(r.next, now)}` : "Blocked";
    if (r.allowed) return `Allowed until ${when(r.deadline, now)}${r.reason === "extension" ? " (extra time)" : ""}`;
    return r.next ? `Outside allowed hours. Next allowed ${when(r.next, now)}` : "Not allowed this week";
  }

  // ---------- the PC right now ----------
  // If it's on when it shouldn't be (blocked, or past bedtime), it's "shut down" a minute later.
  function tick() {
    const now = nowS(), L = db.live;
    if (L.offAt && now >= L.offAt) {
      db.spans.push([L.onSince, L.offAt, "on"]);
      addEvent(L.offAt, "power_off", "PC turned off");
      L.onSince = null;
      L.offAt = null;
    }
    if (L.onSince && !L.offAt && db.settings.enforcement_enabled && !evaluate(now).allowed) {
      const r = evaluate(now);
      L.offAt = now + db.settings.grace_seconds;
      addEvent(now, "shutdown_sent", `Shutdown sent in ${db.settings.grace_seconds}s, ${r.reason === "blocked" ? "blocked" : "outside allowed hours"}`);
    }
  }
  setInterval(tick, 5000);

  function spansBetween(start, end) {
    const now = nowS();
    const spans = db.spans.slice();
    if (db.live.onSince) spans.push([db.live.onSince, Math.min(db.live.offAt || now, now), "on"]);
    const out = [];
    let cursor = start;
    for (const [a, b, st] of spans.sort((x, y) => x[0] - y[0])) {
      if (b <= start || a >= end) continue;
      const s = Math.max(a, start), e = Math.min(b, end);
      if (s > cursor) out.push([cursor, s, "off"]);
      out.push([s, e, st]);
      cursor = Math.max(cursor, e);
    }
    if (cursor < Math.min(end, now)) out.push([cursor, Math.min(end, now), "off"]);
    return out;
  }

  // ---------- routes ----------
  const RANGE = { "24h": 1, "7d": 7, "30d": 30, "90d": 90 };
  const visible = (e) => user()?.is_admin || !SYSTEM.has(e.type);
  const HMRE = /^([01]\d|2[0-3]):[0-5]\d$/;

  function history(q) {
    const now = nowS();
    let start, end;
    if (q.has("start") && q.has("end")) {
      start = +q.get("start");
      end = Math.min(+q.get("end"), now);
      if (end - start < 300) return [400, { detail: "Zoom window must be at least 5 minutes" }];
    } else {
      end = now;
      start = end - RANGE[q.get("range") || "24h"] * 86400;
    }
    const segs = spansBetween(start, end);
    const events = db.events.filter((e) => e.ts >= start && e.ts <= end && visible(e));
    const daily = [];
    for (let d = PCTZ.dayKey(new Date(start * 1000)); d <= PCTZ.dayKey(new Date(end * 1000));) {
      const [a, b] = PCTZ.dayRange(d).map((x) => x / 1000);
      const secs = segs.filter((s) => s[2].startsWith("on")).reduce((n, [x, y]) => n + Math.max(0, Math.min(y, b) - Math.max(x, a)), 0);
      daily.push({ date: d, hours: Math.round((secs / 3600) * 100) / 100 });
      d = PCTZ.dayKey(new Date(b * 1000 + 60e3));
    }
    const count = (t) => events.filter((e) => e.type === t).length;
    const stats = {
      on_hours: Math.round((segs.filter((s) => s[2].startsWith("on")).reduce((n, [a, b]) => n + b - a, 0) / 3600) * 100) / 100,
      turned_on_outside: count("power_on_outside"),
      shutdowns: count("shutdown_sent"),
    };
    if (user()?.is_admin) stats.ssh_problems = count("ssh_unreachable");
    return [200, { start, end, segments: segs, events, daily_hours: daily, stats, event_labels: EVENT_TYPES, event_categories: EVENT_CATEGORIES }];
  }

  function status() {
    tick();
    const now = nowS(), r = evaluate(now), L = db.live, s = db.settings;
    const iso = (t) => (t ? new Date(t * 1000).toISOString() : null);
    const holidayToday = s.holiday.enabled && (!s.holiday.until || PCTZ.dayKey(new Date()) <= s.holiday.until);
    return [200, {
      pc_name: "Gaming PC", checked_at: new Date().toISOString(), online: !!L.onSince, ssh_ok: !!L.onSince, ssh_port_open: !!L.onSince,
      arp_ok: !!L.onSince, arp_enabled: true, allowed: r.allowed, reason: r.reason, deadline: iso(r.deadline), next_allowed: iso(r.next),
      summary: describe(r, now), pending_shutdown_at: L.offAt ? iso(L.offAt) : null, enforcement_enabled: s.enforcement_enabled,
      dry_run: false, problems: s.enforcement_enabled ? [] : ["Enforcement is paused: the PC is only being monitored."],
      block: { ...s.block, effective: r.reason === "blocked" }, extension: s.extension,
      holiday: { enabled: s.holiday.enabled, until: s.holiday.until, applies_today: holidayToday },
    }];
  }

  const localToIso = (v) => {  // "2026-12-09T21:30", read as London time
    const [d, t] = v.split("T");
    const [h, m] = hm(t);
    return new Date(at(d, h, m) * 1000).toISOString();
  };

  const FINGERPRINT = "3F2A 9C1B 77D0 E4A5 0B6E 92C3 D18F 4A07 6E5B C219 8D3F A0E4 57B1 2C96 E803 F4D2";
  function agents() {
    const a = db.agent, now = nowS();
    if (a.code && a.code.expires_at <= now) a.code = null;
    if (a.code && now - a.code.made >= 8) {  // the pretend PC types the code in
      a.pc = { id: a.nextId++, paired_at: now, version: null, checkedIn: false };
      a.code = null;
      addEvent(now, "agent_paired", "PC paired");
    }
    if (a.pc && !a.pc.checkedIn && now - a.pc.paired_at >= 5) Object.assign(a.pc, { version: "0.1.0", checkedIn: true });
    const pc = a.pc && { id: a.pc.id, name: "Gaming PC", paired_at: a.pc.paired_at, version: a.pc.version,
      last_checkin: a.pc.checkedIn ? now - (now % POLL) : null, agent_clock: null };
    return { pc, code: a.code && { code: a.code.code, expires_at: a.code.expires_at }, can_pair: !(a.pc && a.pc.checkedIn),
      fingerprint: FINGERPRINT, port: 8443, problems: [] };
  }

  function route(method, path, q, body) {
    const me = user();
    const who = me ? me.username : null;
    const open = ["/me", "/login", "/logout", "/health"];
    if (!me && !open.includes(path)) return [401, { detail: "Not logged in" }];
    const key = `${method} ${path}`;
    switch (key) {
      case "GET /me":
        return [200, { user: me && { id: me.id, username: me.username, is_admin: !!me.is_admin }, needs_setup: false, timezone: TZNAME }];
      case "POST /login": {
        const u = db.users.find((x) => x.username.toLowerCase() === String(body.username || "").toLowerCase().trim());
        db.me = (u || db.users[0]).id;  // in the demo any password works; unknown names sign in as the admin
        return [200, { ok: true }];
      }
      case "POST /logout": db.me = null; return [200, { ok: true }];
      case "GET /health": return [200, { ok: true }];
      case "GET /status": return status();
      case "GET /history": return history(q);
      case "GET /events": {
        const limit = Math.min(Math.max(+(q.get("limit") || 200), 1), 1000);
        return [200, db.events.filter(visible).slice().sort((a, b) => b.ts - a.ts || b.id - a.id).slice(0, limit)];
      }
      case "POST /block": {
        const until = body.active && body.until ? localToIso(body.until) : null;
        if (until && Date.parse(until) <= Date.now()) return [400, { detail: "That time has already passed" }];
        db.settings.block = { active: !!body.active, until, by: body.active ? who : null };
        if (body.active) addEvent(nowS(), "block_on", until ? `Blocked until ${PCTZ.fmtWhen(new Date(until))}` : "Blocked until unblocked", who);
        else addEvent(nowS(), "block_off", "Unblocked", who);
        if (!body.active && db.live.offAt) db.live.offAt = null;  // the pending shutdown is cancelled
        tick();
        return [200, { ok: true }];
      }
      case "POST /extension": {
        const now = nowS();
        let until;
        if (body.until) until = Date.parse(localToIso(body.until)) / 1000;
        else if (body.minutes) { const r = evaluate(now); until = (r.allowed ? r.deadline : now) + body.minutes * 60; }
        else return [400, { detail: "Give minutes or until" }];
        if (until <= now) return [400, { detail: "That time has already passed" }];
        db.settings.extension = { from: new Date(now * 1000).toISOString(), until: new Date(until * 1000).toISOString(), by: who };
        addEvent(now, "extension", `Allowed until ${PCTZ.fmtWhen(new Date(until * 1000))}`, who);
        if (db.live.offAt && evaluate(now).allowed) db.live.offAt = null;
        return [200, { ok: true }];
      }
      case "DELETE /extension":
        db.settings.extension = { from: null, until: null, by: null };
        addEvent(nowS(), "extension", "Extra time cancelled", who);
        return [200, { ok: true }];
      case "POST /shutdown":
        if (!db.live.onSince) return [502, { detail: "Shutdown failed: the PC is already off" }];
        db.live.offAt = nowS() + (body.seconds ?? 60);
        addEvent(nowS(), "shutdown_sent", `Manual shutdown in ${body.seconds ?? 60}s`, who);
        return [200, { ok: true }];
      case "POST /message":
        if (!db.live.onSince) return [502, { detail: "Couldn't send: the PC is off" }];
        addEvent(nowS(), "message_sent", String(body.message || "").slice(0, 200), who);
        return [200, { ok: true }];
      case "GET /settings": {
        const s = JSON.parse(JSON.stringify(db.settings));
        delete s.block; delete s.extension;
        const version = { commit: "adf38f608e17abd0f2733b1e4cb83eff2a1ac2f2", date: "2026-12-14T04:31:04Z", label: "adf38f6" };
        return [200, { ...s, ...(user()?.is_admin && { version }), event_labels: EVENT_TYPES, timezone: TZNAME,
          pc: { name: "Gaming PC", host: "192.168.1.50", user: "pcadmin", port: 22, arp: true, dry_run: false, host_key: "saved", poll_seconds: POLL } }];
      }
      case "PUT /schedule": {
        const rules = [...Object.values(body.schedule), body.holiday];
        if (rules.some((r) => r.mode === "window" && (!HMRE.test(r.start) || !HMRE.test(r.end)))) return [422, { detail: "Use HH:MM" }];
        const was = db.settings.holiday.enabled;
        db.settings.schedule = body.schedule;
        db.settings.holiday = { ...body.holiday, until: body.holiday.until || null };
        addEvent(nowS(), "schedule_changed", "Daily schedule updated", who);
        if (body.holiday.enabled && !was) addEvent(nowS(), "holiday_on", "Holiday mode on" + (body.holiday.until ? ` until ${body.holiday.until}` : ""), who);
        if (!body.holiday.enabled && was) addEvent(nowS(), "holiday_off", "Holiday mode off", who);
        tick();
        return [200, { ok: true }];
      }
      case "PUT /settings": {
        const was = db.settings.enforcement_enabled;
        Object.assign(db.settings, { warnings: body.warnings, grace_seconds: body.grace_seconds, enforcement_enabled: body.enforcement_enabled,
          notify: { ...body.notify, ntfy_token: body.notify.ntfy_token === "••••" ? db.settings.notify.ntfy_token : body.notify.ntfy_token } });
        if (was !== body.enforcement_enabled) addEvent(nowS(), body.enforcement_enabled ? "enforcement_on" : "enforcement_off", body.enforcement_enabled ? "Enforcement resumed" : "Enforcement paused (monitor only)", who);
        else addEvent(nowS(), "settings_changed", "Warning settings updated", who);
        return [200, { ok: true }];
      }
      case "POST /test-notification":
        return [502, { detail: "The demo doesn't send notifications" }];
      case "GET /agents":
        return me.is_admin ? [200, agents()] : [403, { detail: "Admins only" }];
      case "POST /agents/pairing-code": {
        if (!me.is_admin) return [403, { detail: "Admins only" }];
        if (!agents().can_pair) return [409, { detail: "A PC is already paired with this hub. Unpair it first." }];
        const code = String(Math.floor(Math.random() * 1e6)).padStart(6, "0");
        db.agent.code = { code, expires_at: nowS() + 600, made: nowS() };
        return [200, { code, expires_at: db.agent.code.expires_at }];
      }
      case "DELETE /agents/pairing-code":
        if (!me.is_admin) return [403, { detail: "Admins only" }];
        db.agent.code = null;
        return [200, { ok: true }];
      case "POST /me/password":
        return [200, { ok: true }];
      case "GET /users":
        return me.is_admin ? [200, db.users] : [403, { detail: "Admins only" }];
      case "POST /users":
        if (!me.is_admin) return [403, { detail: "Admins only" }];
        if (db.users.some((u) => u.username.toLowerCase() === body.username.toLowerCase())) return [400, { detail: "That username is taken" }];
        db.users.push({ id: db.nextUserId++, username: body.username, is_admin: body.is_admin ? 1 : 0, created_at: nowS() });
        return [200, { ok: true }];
    }
    let m = path.match(/^\/users\/(\d+)\/password$/);
    if (m && method === "POST") return me.is_admin ? [200, { ok: true }] : [403, { detail: "Admins only" }];
    m = path.match(/^\/agents\/(\d+)$/);
    if (m && method === "DELETE") {
      if (!me.is_admin) return [403, { detail: "Admins only" }];
      if (!db.agent.pc || db.agent.pc.id !== +m[1]) return [404, { detail: "That PC isn't paired" }];
      db.agent.pc = null;
      addEvent(nowS(), "agent_unpaired", "PC unpaired", who);
      return [200, { ok: true }];
    }
    m = path.match(/^\/users\/(\d+)$/);
    if (m && method === "DELETE") {
      if (!me.is_admin) return [403, { detail: "Admins only" }];
      if (+m[1] === me.id) return [400, { detail: "You can't delete your own account" }];
      db.users = db.users.filter((u) => u.id !== +m[1]);
      return [200, { ok: true }];
    }
    return [404, { detail: "Not found" }];
  }

  // ---------- intercept the page's /api/ requests ----------
  const realFetch = window.fetch.bind(window);
  window.fetch = async (input, opts = {}) => {
    const url = new URL(typeof input === "string" ? input : input.url, location.href);
    const i = url.pathname.indexOf("/api/");
    if (i < 0) return realFetch(input, opts);
    await new Promise((r) => setTimeout(r, 60 + Math.random() * 120));  // feel like a network
    let result;
    try {
      result = route((opts.method || "GET").toUpperCase(), url.pathname.slice(i + 4), url.searchParams, opts.body ? JSON.parse(opts.body) : {});
    } catch (e) {
      console.error(e);
      result = [500, { detail: "Something went wrong in the demo" }];
    }
    return new Response(JSON.stringify(result[1]), { status: result[0], headers: { "Content-Type": "application/json" } });
  };

  // ---------- demo banner ----------
  function banner() {
    const css = document.createElement("style");
    css.textContent = `
      .demo-banner { display: flex; flex-wrap: wrap; align-items: center; justify-content: center; gap: 6px 14px; padding: 8px 14px;
        font-size: .85rem; background: color-mix(in srgb, var(--accent) 14%, var(--surface)); border-bottom: 1px solid var(--border); }
      .demo-banner b { font-weight: 650; }
      .demo-banner .seg button { padding: 3px 10px; font-size: .82rem; }
      .demo-banner a { white-space: nowrap; }`;
    document.head.appendChild(css);
    const el = document.createElement("div");
    el.className = "demo-banner";
    el.innerHTML = `<span><b>Demo</b> · Not connected to a real PC. Made-up data; changes reset when you reload.</span>
      <span class="seg" role="group" aria-label="View the demo as">
        <button data-as="1" class="active">View as admin</button><button data-as="2">View as a parent</button></span>
      <a href="https://github.com/riddlerrr-dev/PC-Monitor">Source on GitHub</a>`;
    document.body.prepend(el);
    el.querySelectorAll("[data-as]").forEach((b) => b.addEventListener("click", () => {
      db.me = +b.dataset.as;
      el.querySelectorAll("[data-as]").forEach((x) => x.classList.toggle("active", x === b));
      window.boot();  // app.js: reload the signed-in user and redraw everything
    }));
  }

  generate();
  banner();
})();
