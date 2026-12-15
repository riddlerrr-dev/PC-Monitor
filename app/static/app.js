"use strict";
/* PC Monitor front end: plain JS, no build step. */

const $ = (s, el = document) => el.querySelector(s);
const $$ = (s, el = document) => [...el.querySelectorAll(s)];
const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
const css = (name) => getComputedStyle(document.documentElement).getPropertyValue(name).trim();

const DAYS = [["mon", "Monday"], ["tue", "Tuesday"], ["wed", "Wednesday"], ["thu", "Thursday"], ["fri", "Friday"], ["sat", "Saturday"], ["sun", "Sunday"]];

const state = {
  me: null, status: null, history: null, range: "24h", zoom: null, labels: {}, categories: {}, settings: null,
  lanesOff: new Set(), selected: null, openGroups: new Set(),
};
let dailyChart = null;

// ---------- API ----------
async function api(path, opts = {}) {
  const res = await fetch(path, {
    method: opts.method || "GET",
    headers: { "Content-Type": "application/json", "X-Requested-With": "pcmonitor" },
    body: opts.body ? JSON.stringify(opts.body) : undefined,
    credentials: "same-origin",
  });
  if (res.status === 401 && !path.startsWith("/api/login")) { showLogin(); throw new Error("Signed out"); }
  let data = null;
  try { data = await res.json(); } catch { /* empty */ }
  if (!res.ok) {
    let msg = data?.detail ?? res.statusText;
    if (Array.isArray(msg)) msg = msg.map((d) => d.msg?.replace(/^Value error, /, "")).join("; ");
    throw new Error(msg);
  }
  return data;
}

function toast(msg, err = false) {
  const t = $("#toast");
  t.textContent = msg;
  t.className = "toast" + (err ? " err" : "");
  t.hidden = false;
  clearTimeout(toast._t);
  toast._t = setTimeout(() => (t.hidden = true), err ? 6000 : 2800);
}

async function act(fn, okMsg) {
  try { await fn(); if (okMsg) toast(okMsg); await refreshStatus(); }
  catch (e) { toast(e.message, true); }
}

// ---------- time helpers (static/tz.js) ----------
const { fmt, parts, fmtTime, fmtWhen, fmtDate, localInput, tzAt, setZone } = PCTZ;
function ago(d) {
  const s = Math.round((Date.now() - d) / 1000);
  if (s < 10) return "just now";
  if (s < 60) return `${s}s ago`;
  return `${Math.round(s / 60)} min ago`;
}
// Events a PC reported itself can come late (it was offline) or with a time that looked wrong
function timeNote(e) {
  if (e.doubtful) {
    const said = e.claimed_ts ? ` (it said ${fmtWhen(new Date(e.claimed_ts * 1000))})` : "";
    return ` <span class="tag">${esc("PC clock looked wrong" + said)}</span>`;
  }
  return e.late ? ` <span class="tag">reported late</span>` : "";
}
function hoursLabel(h) {
  if (h < 1) return `${Math.round(h * 60)}m`;
  const hh = Math.floor(h), mm = Math.round((h - hh) * 60);
  return mm ? `${hh}h ${mm}m` : `${hh}h`;
}

// ---------- auth ----------
function showLogin(needsSetup = false) {
  $("#app-view").hidden = true;
  $("#topbar").hidden = true;
  $("#login-view").hidden = false;
  $("#setup-confirm").hidden = !needsSetup;
  $("#login-form").dataset.setup = needsSetup ? "1" : "";
  $("#login-intro").textContent = needsSetup ? "First run: create the admin account." : "Sign in to manage the PC.";
  $("#login-btn").textContent = needsSetup ? "Create account" : "Sign in";
}

$("#login-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const f = new FormData(e.target);
  const err = $("#login-error");
  err.hidden = true;
  try {
    if (e.target.dataset.setup) {
      if (f.get("password") !== f.get("confirm")) throw new Error("Passwords don't match");
      await api("/api/setup", { method: "POST", body: { username: f.get("username"), password: f.get("password"), is_admin: true } });
    } else {
      await api("/api/login", { method: "POST", body: { username: f.get("username"), password: f.get("password") } });
    }
    e.target.reset();
    await boot();
  } catch (ex) { err.textContent = ex.message; err.hidden = false; }
});

$("#logout").addEventListener("click", async () => { await api("/api/logout", { method: "POST" }).catch(() => {}); showLogin(); });

// ---------- tabs ----------
$$(".tabs button").forEach((b) => b.addEventListener("click", () => switchTab(b.dataset.tab)));
function switchTab(tab) {
  $$(".tabs button").forEach((b) => b.classList.toggle("active", b.dataset.tab === tab));
  $$(".tab").forEach((s) => (s.hidden = s.id !== "tab-" + tab));
  if (tab === "schedule" || tab === "settings") loadSettings();
  if (tab === "users") loadUsers();
  if (tab === "overview") refreshHistory();
  history.replaceState(null, "", "#" + tab);
}

// ---------- status ----------
async function refreshStatus() {
  const s = await api("/api/status");
  state.status = s;
  $("#pc-name").textContent = s.pc_name;

  const dot = $("#status-dot");
  dot.className = "status-dot " + (s.online ? (s.ssh_ok ? "on" : "nossh") : "off");
  $("#status-label").textContent = s.online ? (s.ssh_ok ? "On" : s.ssh_port_open ? "On (SSH login failing)" : "On (can't reach SSH)") : "Off";
  $("#status-checked").textContent = s.checked_at ? "Checked " + ago(new Date(s.checked_at)) : "";
  $("#status-summary").textContent = s.summary || "";
  if (s.monitor_stale) {
    // The monitor has stopped checking: don't show its last answer as if it were current
    dot.className = "status-dot nossh";
    $("#status-label").textContent = "Monitor not responding" + (s.checked_at ? " – last checked " + ago(new Date(s.checked_at)) : "");
    $("#status-checked").textContent = "";
    $("#status-summary").textContent = "The PC isn't being checked, so the schedule isn't being enforced. Restarting the server should fix it.";
  }

  const p = $("#pending");
  if (s.pending_shutdown_at && !s.monitor_stale) {
    const at = new Date(s.pending_shutdown_at);
    p.hidden = false;
    p.textContent = at > Date.now() ? `Shutdown scheduled for ${fmtTime(at)}` : "Shutdown in progress…";
  } else p.hidden = true;

  const chips = [];
  if (s.holiday?.applies_today) chips.push(`<span class="chip">Holiday mode${s.holiday.until ? " until " + esc(fmtDate(s.holiday.until, { day: "numeric", month: "short" })) : ""}</span>`);
  if (s.extension?.until && new Date(s.extension.until) > Date.now()) chips.push(`<span class="chip">Extra time until ${fmtTime(new Date(s.extension.until))}${s.extension.by ? " · " + esc(s.extension.by) : ""}</span>`);
  if (!s.enforcement_enabled) chips.push(`<span class="chip warn">Monitor only</span>`);
  if (s.dry_run) chips.push(`<span class="chip warn">Dry run: commands aren't really sent</span>`);
  $("#status-chips").innerHTML = chips.join("");

  $("#problems").innerHTML = (s.problems || []).map((t) => `<div class="banner">${esc(t)}</div>`).join("");

  // Block button
  const blocked = !!s.block?.effective;
  const bb = $("#block-btn");
  bb.setAttribute("aria-pressed", blocked);
  $("#block-btn-label").textContent = blocked ? "Blocked. Tap to unblock" : "Block PC";
  $("#block-opts").hidden = blocked;
  $("#block-desc").textContent = blocked
    ? (s.block.until ? `Blocked until ${fmtWhen(new Date(s.block.until))}` : "Blocked until someone unblocks it") + (s.block.by ? ` (by ${s.block.by})` : "") + "."
    : "Blocked means it gets shut down whenever it's switched on, whatever the schedule says.";

  const ext = s.extension?.until && new Date(s.extension.until) > Date.now();
  $("#ext-cancel").hidden = !ext;
  $("#ext-desc").textContent = ext ? `Allowed until ${fmtWhen(new Date(s.extension.until))} (given by ${s.extension.by}).` : "Extra time is added to the end of today's allowed time.";
}

// ---------- controls ----------
$("#block-until").addEventListener("change", (e) => {
  const c = $("#block-custom");
  c.hidden = e.target.value !== "custom";
  if (!c.hidden && !c.value) c.value = localInput(tzAt(1, 7));
});
$("#block-btn").addEventListener("click", () => {
  const blocked = $("#block-btn").getAttribute("aria-pressed") === "true";
  if (blocked) return act(() => api("/api/block", { method: "POST", body: { active: false } }), "Unblocked");
  const v = $("#block-until").value;
  let until = null;
  if (v === "1h") until = localInput(new Date(Date.now() + 36e5));
  else if (v === "morning") until = localInput(tzAt(1, 7));
  else if (v === "custom") until = $("#block-custom").value || null;
  act(() => api("/api/block", { method: "POST", body: { active: true, until } }), "Blocked");
});
$$("[data-ext]").forEach((b) => b.addEventListener("click", () =>
  act(() => api("/api/extension", { method: "POST", body: { minutes: +b.dataset.ext } }), `Added ${b.textContent.replace("+", "")}`)));
$("#ext-until-btn").addEventListener("click", () => {
  const v = $("#ext-until").value;
  if (!v) return toast("Pick a time first", true);
  act(() => api("/api/extension", { method: "POST", body: { until: v } }), "Extra time given");
});
$("#ext-cancel").addEventListener("click", () => act(() => api("/api/extension", { method: "DELETE" }), "Extra time cancelled"));
$("#shutdown-btn").addEventListener("click", () => {
  if (!confirm("Shut the PC down? It gets a 60-second warning first.")) return;
  act(() => api("/api/shutdown", { method: "POST", body: { seconds: 60 } }), "Shutdown sent");
});
$("#message-btn").addEventListener("click", () => {
  const m = prompt("Message to show on the PC:");
  if (m) act(async () => { await api("/api/message", { method: "POST", body: { message: m } }); refreshHistory(); }, "Message sent");
});

// ---------- history: power graph, event strip, zoom ----------
// The graph is SVG drawn here: a power chart (when the PC was on) and, under it, one row per kind
// of event. Markers too close to tell apart merge into one with a count; zooming in splits them.
const LANE_COLOR = { enforcement: "--ev-enforce", changes: "--ev-change", system: "--ev-alert", messages: "--ev-message" };
const STATE_TEXT = { on: "On", on_no_ssh: "On, but SSH not answering", off: "Off", unknown: "No data (monitor offline)" };
const G = { left: 96, right: 10, powerTop: 10, powerH: 58, laneTop: 92, laneH: 28, axisH: 22 };
const MIN_ZOOM = 5 * 60;  // seconds
const categoryOf = (type) => (state.categories && state.categories[type]) || "power";

function lanesShown() {
  return PCTL.LANES.filter((l) => (!l.adminOnly || state.me?.is_admin) && !state.lanesOff.has(l.id));
}
function loadLanePrefs() {
  try { state.lanesOff = new Set(JSON.parse(localStorage.getItem("pcm.lanesOff") || "[]")); }
  catch { state.lanesOff = new Set(); }
}
function saveLanePrefs() {
  try { localStorage.setItem("pcm.lanesOff", JSON.stringify([...state.lanesOff])); } catch { /* private mode */ }
}

$$("#range button").forEach((b) => b.addEventListener("click", () => {
  state.range = b.dataset.range;
  state.zoom = null;
  $$("#range button").forEach((x) => x.classList.toggle("active", x === b));
  refreshHistory();
}));
$("#zoom-reset").addEventListener("click", () => { state.zoom = null; refreshHistory(); });

function renderFilters() {
  const lanes = PCTL.LANES.filter((l) => !l.adminOnly || state.me?.is_admin);
  $("#filters").innerHTML = lanes.map((l) =>
    `<button class="filter" data-lane="${l.id}" aria-pressed="${!state.lanesOff.has(l.id)}"><i style="background:${css(LANE_COLOR[l.id])}"></i>${esc(l.label)}${l.adminOnly ? ' <span class="muted">(admins)</span>' : ""}</button>`).join("");
  $$("#filters .filter").forEach((b) => b.addEventListener("click", () => {
    const id = b.dataset.lane;
    state.lanesOff.has(id) ? state.lanesOff.delete(id) : state.lanesOff.add(id);
    saveLanePrefs();
    renderFilters();
    drawTimeline();
  }));
  $("#legend").innerHTML =
    `<span><i style="background:${css("--on")}"></i>PC on</span>` +
    `<span><i style="background:${css("--nossh")}"></i>On, but SSH not answering</span>` +
    `<span><i class="hatch-swatch"></i>No data (monitor offline)</span>` +
    `<span><svg width="12" height="12" aria-hidden="true"><path d="M6 1 L11 6 L6 11 L1 6 Z" style="fill:${css("--ev-enforce")}"/></svg>Turned on out of hours</span>` +
    `<span><svg width="12" height="12" aria-hidden="true"><rect x="1" y="1" width="10" height="10" rx="3" style="fill:${css("--ev-message")}"/></svg>Message sent</span>`;
}

let historyRequest = 0;  // only the latest request may draw, so a slow older one can't overwrite a newer range
async function refreshHistory() {
  const mine = ++historyRequest;
  try {
    const q = state.zoom ? `start=${state.zoom.start}&end=${state.zoom.end}` : `range=${state.range}`;
    const h = await api("/api/history?" + q);
    if (mine !== historyRequest) return;
    state.history = h;
    state.labels = h.event_labels;
    state.categories = h.event_categories;
    renderTiles(h);
    renderZoomBar();
    drawTimeline();
    drawDaily(h);
  } catch (e) { if (e.message !== "Signed out") console.error(e); }
  loadEvents();
}

function renderZoomBar() {
  $("#zoom-bar").hidden = !state.zoom;
  // While zoomed, none of the fixed ranges is what's shown
  $$("#range button").forEach((x) => x.classList.toggle("active", !state.zoom && x.dataset.range === state.range));
  if (!state.zoom) return;
  const a = new Date(state.zoom.start * 1000), b = new Date(state.zoom.end * 1000);
  const day = PCTZ.dayRange(PCTZ.dayKey(a));
  if (+a === day[0] && +b === day[1]) {
    $("#zoom-label").textContent = `Zoomed to ${fmt({ weekday: "short", day: "numeric", month: "short" }).format(a)}`;
    return;
  }
  const sameDay = PCTZ.dayKey(a) === PCTZ.dayKey(b);
  $("#zoom-label").textContent = `Zoomed to ${fmtWhen(a)} – ${sameDay ? fmtTime(b) : fmtWhen(b)}`;
}

function renderTiles(h) {
  const rangeLabel = state.zoom ? "zoomed window"
    : { "24h": "last 24 hours", "7d": "last 7 days", "30d": "last 30 days", "90d": "last 90 days" }[state.range];
  const t = (k, v, s) => `<div class="tile"><div class="k">${k}</div><div class="v">${v}</div><div class="s">${s}</div></div>`;
  $("#tiles").innerHTML =
    t("Time on", hoursLabel(h.stats.on_hours), rangeLabel) +
    t("Turned on outside hours", h.stats.turned_on_outside, rangeLabel) +
    t("Shutdowns sent", h.stats.shutdowns, rangeLabel) +
    ("ssh_problems" in h.stats
      ? t("SSH problems", h.stats.ssh_problems, h.stats.ssh_problems ? "check SSH on the PC" : rangeLabel) : "");
}

// Geometry of the current drawing, used by hover, tap and zoom
let geo = null;

function drawTimeline() {
  const h = state.history, svg = $("#timeline");
  if (!h) return;
  const W = Math.max(280, svg.parentElement.clientWidth);
  const lanes = lanesShown();
  const narrow = W < 480;
  const left = narrow ? 76 : G.left;
  const H = G.laneTop + Math.max(lanes.length, 1) * G.laneH + G.axisH;
  const t0 = h.start * 1000, t1 = h.end * 1000, X0 = left, X1 = W - G.right;
  const xOf = (ms) => X0 + ((ms - t0) / (t1 - t0)) * (X1 - X0);
  geo = { t0, t1, X0, X1, W, H, xOf, lanes, clusters: {} };

  const p = [];
  p.push(`<defs><pattern id="hatch" patternUnits="userSpaceOnUse" width="6" height="6" patternTransform="rotate(45)"><line x1="0" y1="0" x2="0" y2="6" style="stroke:${css("--grid")};stroke-width:2"/></pattern></defs>`);
  const lastLaneY = G.laneTop + (Math.max(lanes.length, 1) - 1) * G.laneH;
  // Grid and axis
  for (const tk of PCTL.ticks(t0, t1, PCTZ, Math.max(3, Math.floor((X1 - X0) / 56))).ticks) {
    const x = xOf(tk.t);
    p.push(`<line x1="${x}" x2="${x}" y1="${G.powerTop}" y2="${lastLaneY + 10}" style="stroke:${css("--grid")};stroke-width:1"/>`);
    p.push(`<text x="${x}" y="${H - 6}" text-anchor="middle" class="ax">${esc(tk.label)}</text>`);
  }
  const base = G.powerTop + G.powerH;
  p.push(`<text x="0" y="${G.powerTop + G.powerH / 2 + 4}" class="lane-label">Power</text>`);
  p.push(`<line x1="${X0}" x2="${X1}" y1="${base}" y2="${base}" style="stroke:${css("--border")};stroke-width:1"/>`);
  // Power: on (blue), on without SSH (amber), no data (hatched). A brief power-on is drawn at least
  // 3 px wide so it never vanishes when zoomed out.
  for (const [a, b, st] of h.segments) {
    if (st === "off") continue;
    const xa = xOf(a * 1000), w = Math.max(xOf(b * 1000) - xa, st === "unknown" ? 0 : 3);
    if (st === "unknown") {
      p.push(`<rect x="${xa}" y="${G.powerTop}" width="${w}" height="${G.powerH}" fill="url(#hatch)"/>`);
      continue;
    }
    const c = css(st === "on" ? "--on" : "--nossh");
    p.push(`<rect x="${xa}" y="${G.powerTop + 6}" width="${w}" height="${G.powerH - 6}" style="fill:${c};fill-opacity:${st === "on" ? 0.28 : 0.55}"/>`);
    p.push(`<rect x="${xa}" y="${G.powerTop + 5}" width="${w}" height="2" style="fill:${c}"/>`);
  }
  // Event rows
  if (!lanes.length) p.push(`<text x="${X0}" y="${G.laneTop + 4}" class="ax">All event rows are hidden</text>`);
  lanes.forEach((lane, i) => {
    const y = G.laneTop + i * G.laneH, color = css(LANE_COLOR[lane.id]);
    p.push(`<text x="0" y="${y + 4}" class="lane-label">${esc(lane.label)}</text>`);
    p.push(`<line x1="${X0}" x2="${X1}" y1="${y}" y2="${y}" style="stroke:${css("--border")};stroke-width:1"/>`);
    const evs = h.events.filter((e) => categoryOf(e.type) === lane.id);
    const clusters = PCTL.cluster(evs, xOf);
    geo.clusters[lane.id] = clusters;
    clusters.forEach((c, j) => {
      const n = c.items.length, k = `${lane.id}:${j}`;
      const sel = state.selected === k ? " sel" : "";
      const name = n > 1 ? PCTL.summarise(c.items, state.labels, lane.label).title : state.labels[c.items[0].type];
      p.push(`<g class="mk${sel}" data-k="${k}" tabindex="0" role="button" aria-label="${esc(name)} at ${esc(fmtTime(new Date(c.items[0].ts * 1000)))}">`);
      p.push(`<rect x="${c.x0 - 14}" y="${y - 13}" width="${c.x1 - c.x0 + 28}" height="26" fill="transparent"/>`);  // generous hit area
      if (n > 1) {
        p.push(`<rect x="${c.x0 - 10}" y="${y - 9}" width="${c.x1 - c.x0 + 20}" height="18" rx="9" style="fill:${color};fill-opacity:0.18"/>`);
        p.push(`<circle class="dot" cx="${c.x0}" cy="${y}" r="8.5" style="fill:${color}"/>`);
        p.push(`<text x="${c.x0}" y="${y + 3.8}" text-anchor="middle" class="count">${n > 99 ? "99+" : n}</text>`);
      } else if (c.items[0].type === "message_sent") {
        p.push(`<rect class="dot" x="${c.x0 - 5.5}" y="${y - 5.5}" width="11" height="11" rx="3" style="fill:${color}"/>`);
      } else if (c.items[0].type === "power_on_outside") {
        p.push(`<path class="dot" d="M${c.x0} ${y - 6.5} L${c.x0 + 6.5} ${y} L${c.x0} ${y + 6.5} L${c.x0 - 6.5} ${y} Z" style="fill:${color}"/>`);
      } else {
        p.push(`<circle class="dot" cx="${c.x0}" cy="${y}" r="5.5" style="fill:${color}"/>`);
      }
      p.push(`</g>`);
    });
  });
  // Hover line and drag-to-zoom selection (moved by the pointer handlers)
  p.push(`<line id="hover-line" x1="0" x2="0" y1="${G.powerTop}" y2="${lastLaneY + 10}" visibility="hidden" style="stroke:${css("--text-2")};stroke-width:1;stroke-dasharray:3 3"/>`);
  p.push(`<rect id="zoom-sel" x="0" y="${G.powerTop}" width="0" height="${lastLaneY + 10 - G.powerTop}" visibility="hidden" style="fill:${css("--accent")};fill-opacity:0.12;stroke:${css("--accent")};stroke-width:1"/>`);

  svg.setAttribute("viewBox", `0 0 ${W} ${H}`);
  svg.setAttribute("width", W);
  svg.setAttribute("height", H);
  svg.innerHTML = p.join("");
  $$(".mk", svg).forEach((m) => {
    m.addEventListener("focus", () => selectCluster(m.dataset.k));
    m.addEventListener("keydown", (e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); selectCluster(m.dataset.k); } });
  });
  if (!state.selected) showPanelHint();
}

// ---------- details panel ----------
function showPanelHint() {
  $("#detail").innerHTML = `<span class="muted">Hover over or tap the graph for details.</span>`;
}

function selectCluster(k) {
  if (!geo) return;
  const [laneId, j] = k.split(":");
  const c = geo.clusters[laneId]?.[+j];
  if (!c) return;
  state.selected = k;
  $$("#timeline .mk").forEach((m) => m.classList.toggle("sel", m.dataset.k === k));
  const lane = PCTL.LANES.find((l) => l.id === laneId), items = c.items, n = items.length;
  const when = (e) => fmtTime(new Date(e.ts * 1000));
  const sw = `<i class="sw" style="background:${css(LANE_COLOR[laneId])}"></i>`;
  let html;
  if (n === 1) {
    const e = items[0];
    html = `<div class="d-head">${sw}<b>${esc(state.labels[e.type] || e.type)}</b><span class="muted"> · ${esc(fmtWhen(new Date(e.ts * 1000)))}</span></div>` +
      `<div>${esc(e.message)}${timeNote(e)}${e.user ? ` <span class="muted">· ${esc(e.user)}</span>` : ""}</div>`;
  } else {
    const s = PCTL.summarise(items, state.labels, lane.label);
    const span = when(items[0]) === when(items[n - 1]) ? "" : `–${when(items[n - 1])}`;
    html = `<div class="d-head">${sw}<b>${esc(s.title)}</b><span class="muted"> · ${esc(fmtWhen(new Date(items[0].ts * 1000)) + span)}</span></div>` +
      (s.detail ? `<div>${esc(s.detail)}</div>` : "") +
      items.slice(0, 3).map((e) => `<div class="d-row"><span class="muted">${esc(when(e))}</span> ${esc(state.labels[e.type] || e.type)} · ${esc(e.message)}${timeNote(e)}${e.user ? ` · ${esc(e.user)}` : ""}</div>`).join("") +
      (n > 3 ? `<div class="muted">and ${n - 3} more. Zoom in to see them separately, or see the event log.</div>` : "");
  }
  $("#detail").innerHTML = html;
}

function showPowerAt(ms) {
  const h = state.history, t = ms / 1000;
  const seg = h.segments.find(([a, b]) => t >= a && t < b);
  if (!seg) return showPanelHint();
  const [a, b, st] = seg;
  const mins = Math.round((b - a) / 60);
  const dur = mins >= 60 ? `${Math.floor(mins / 60)} h ${mins % 60} min` : `${mins} min`;
  state.selected = null;
  $$("#timeline .mk").forEach((m) => m.classList.remove("sel"));
  const sw = st === "on" || st === "on_no_ssh" ? `<i class="sw" style="background:${css(st === "on" ? "--on" : "--nossh")}"></i>` : "";
  const from = new Date(a * 1000), to = new Date(b * 1000);
  const toText = PCTZ.dayKey(from) === PCTZ.dayKey(to) ? fmtTime(to) : fmtWhen(to);
  $("#detail").innerHTML = `<div class="d-head">${sw}<b>${STATE_TEXT[st]}</b><span class="muted"> · ${esc(fmtWhen(from))} – ${esc(toText)} (${dur})</span></div>`;
}

// ---------- pointer: hover, tap, drag to zoom, pinch to zoom ----------
const svgEl = $("#timeline");
const pointers = new Map();
let drag = null, pinch = null;

function svgX(evt) {
  const r = svgEl.getBoundingClientRect();
  return ((evt.clientX - r.left) / r.width) * geo.W;
}
const msAt = (x) => geo.t0 + ((x - geo.X0) / (geo.X1 - geo.X0)) * (geo.t1 - geo.t0);
const inPlot = (x) => geo && x >= geo.X0 && x <= geo.X1;

function setHoverLine(x) {
  const l = $("#hover-line");
  if (!l) return;
  if (x === null) { l.setAttribute("visibility", "hidden"); return; }
  l.setAttribute("x1", x); l.setAttribute("x2", x); l.setAttribute("visibility", "visible");
}
function setSelection(xa, xb) {
  const r = $("#zoom-sel");
  if (!r) return;
  if (xa === null) { r.setAttribute("visibility", "hidden"); return; }
  const lo = Math.max(geo.X0, Math.min(xa, xb)), hi = Math.min(geo.X1, Math.max(xa, xb));
  r.setAttribute("x", lo); r.setAttribute("width", Math.max(0, hi - lo)); r.setAttribute("visibility", "visible");
}

function zoomTo(startMs, endMs) {
  const now = Date.now();
  let a = Math.round(startMs / 1000), b = Math.round(Math.min(endMs, now) / 1000);
  if (b - a < MIN_ZOOM) { const mid = (a + b) / 2; a = Math.round(mid - MIN_ZOOM / 2); b = a + MIN_ZOOM; }
  if (b * 1000 > now) { b = Math.floor(now / 1000); a = b - Math.max(MIN_ZOOM, b - a); }
  const max = 90 * 86400;
  if (b - a > max) a = b - max;
  state.zoom = { start: a, end: b };
  state.selected = null;
  refreshHistory();
}

svgEl.addEventListener("pointerdown", (e) => {
  if (!geo) return;
  pointers.set(e.pointerId, e);
  if (pointers.size === 2) {
    // Two fingers: pinch to zoom, anchored on the point between them
    const [p1, p2] = [...pointers.values()];
    const mid = (svgX(p1) + svgX(p2)) / 2;
    pinch = { d0: Math.abs(svgX(p1) - svgX(p2)) || 1, mid: msAt(mid), span: geo.t1 - geo.t0, target: null };
    drag = null;
    return;
  }
  const x = svgX(e);
  if (e.pointerType === "mouse" && e.button === 0 && inPlot(x) && !e.target.closest(".mk")) {
    drag = { x0: x, x1: x };
    svgEl.setPointerCapture(e.pointerId);
  }
});

svgEl.addEventListener("pointermove", (e) => {
  if (!geo) return;
  if (pointers.has(e.pointerId)) pointers.set(e.pointerId, e);
  if (pinch && pointers.size === 2) {
    const [p1, p2] = [...pointers.values()];
    const d = Math.abs(svgX(p1) - svgX(p2)) || 1;
    const span = Math.max(MIN_ZOOM * 1000, pinch.span * (pinch.d0 / d));
    pinch.target = [pinch.mid - span / 2, pinch.mid + span / 2];
    setSelection(geo.xOf(pinch.target[0]), geo.xOf(pinch.target[1]));
    return;
  }
  const x = svgX(e);
  if (drag) { drag.x1 = x; setSelection(drag.x0, drag.x1); setHoverLine(null); return; }
  if (e.pointerType !== "mouse") return;
  const mk = e.target.closest(".mk");
  if (mk) { setHoverLine(null); if (state.selected !== mk.dataset.k) selectCluster(mk.dataset.k); return; }
  if (inPlot(x)) { setHoverLine(x); showPowerAt(msAt(x)); } else setHoverLine(null);
});

function endPointer(e) {
  if (!geo) return;
  const wasPinch = pinch && pointers.size === 2;
  pointers.delete(e.pointerId);
  if (wasPinch) {
    const target = pinch.target;
    pinch = null;
    setSelection(null);
    if (target) zoomTo(target[0], target[1]);
    return;
  }
  if (pinch) return;  // second finger of a finished pinch
  if (drag) {
    const { x0, x1 } = drag;
    drag = null;
    setSelection(null);
    if (Math.abs(x1 - x0) > 6) {
      const lo = Math.max(geo.X0, Math.min(x0, x1)), hi = Math.min(geo.X1, Math.max(x0, x1));
      zoomTo(msAt(lo), msAt(hi));
      return;
    }
  }
  if (e.type !== "pointerup") return;
  // A click or tap: on a marker shows it, elsewhere shows the power state at that time
  const mk = e.target.closest(".mk");
  if (mk) selectCluster(mk.dataset.k);
  else if (inPlot(svgX(e))) showPowerAt(msAt(svgX(e)));
}
svgEl.addEventListener("pointerup", endPointer);
svgEl.addEventListener("pointercancel", endPointer);
svgEl.addEventListener("pointerleave", (e) => { if (e.pointerType === "mouse" && !drag) setHoverLine(null); });

let resizeTimer;
addEventListener("resize", () => { clearTimeout(resizeTimer); resizeTimer = setTimeout(drawTimeline, 150); });

// ---------- hours per day ----------
function drawDaily(h) {
  const card = $("#daily-card");
  const days = h.daily_hours;
  card.hidden = days.length < 3;
  if (card.hidden) return;
  const labels = days.map((d) => d.date);
  const short = days.length <= 8;
  const cfg = {
    type: "bar",
    data: { labels, datasets: [{ label: "Hours on", data: days.map((d) => d.hours), backgroundColor: css("--on"),
      borderRadius: { topLeft: 4, topRight: 4 }, borderSkipped: "bottom", maxBarThickness: 28, categoryPercentage: 0.85, barPercentage: 0.9 }] },
    options: {
      animation: false, responsive: true, maintainAspectRatio: false,
      onClick: (evt, els) => {
        if (!els.length) return;
        const [a, b] = PCTZ.dayRange(labels[els[0].index]);
        zoomTo(a, b);
        $("#timeline").scrollIntoView({ behavior: "smooth", block: "center" });  // the graph is above this chart
      },
      onHover: (evt, els) => { evt.native.target.style.cursor = els.length ? "pointer" : "default"; },
      scales: {
        x: { grid: { display: false }, border: { display: false },
             ticks: { color: css("--muted"), maxRotation: 0, autoSkipPadding: 10,
                      callback: (v, i) => fmtDate(labels[i], short ? { weekday: "short" } : { day: "numeric", month: "short" }) } },
        y: { beginAtZero: true, grid: { color: css("--grid") }, border: { display: false }, ticks: { color: css("--muted"), callback: (v) => v + "h" } },
      },
      plugins: { legend: { display: false },
        tooltip: { callbacks: {
          title: (items) => fmtDate(labels[items[0].dataIndex], { weekday: "long", day: "numeric", month: "long" }),
          label: (item) => "On for " + hoursLabel(item.raw),
          footer: () => "Click to zoom to this day" } } },
    },
  };
  if (dailyChart) dailyChart.destroy();
  dailyChart = new Chart($("#daily"), cfg);
}

// ---------- event log: runs of related events collapse into one row ----------
async function loadEvents() {
  try {
    const evs = await api("/api/events?limit=300");
    const colorOf = (type) => css(LANE_COLOR[categoryOf(type)] || "--ev-power");
    const label = (e) => esc(state.labels[e.type] || e.type);
    const row = (e, cls = "") => `<tr class="${cls}"><td>${esc(fmtWhen(new Date(e.ts * 1000)))}</td><td><span class="ev"><i style="background:${colorOf(e.type)}"></i>${label(e)}</span></td><td>${esc(e.message)}${timeNote(e)}</td><td>${esc(e.user || "")}</td></tr>`;
    const out = [];
    for (const r of PCTL.groupLog(evs, categoryOf)) {
      if (!r.group) { out.push(row(r.event)); continue; }
      const items = r.items, newest = items[0], oldest = items[items.length - 1];
      const key = String(oldest.id);  // stays the same as newer events arrive, so it stays open
      const open = state.openGroups.has(key);
      const lane = PCTL.LANES.find((l) => l.id === r.key);
      const s = PCTL.summarise(items, state.labels, lane ? lane.label : "Events");
      const by = [...new Set(items.map((e) => e.user).filter(Boolean))].join(", ");
      const first = fmtWhen(new Date(oldest.ts * 1000)), last = fmtTime(new Date(newest.ts * 1000));
      const span = first.endsWith(last) ? first : `${first}–${last}`;  // all in the same minute: one time
      out.push(`<tr class="grp" data-g="${key}" tabindex="0" role="button" aria-expanded="${open}"><td>${esc(span)}</td>` +
        `<td><span class="ev"><span class="chev" aria-hidden="true">${open ? "▾" : "▸"}</span><i style="background:${css(LANE_COLOR[r.key] || "--ev-power")}"></i>${esc(s.title)}</span></td>` +
        `<td>${esc(s.detail)}</td><td>${esc(by)}</td></tr>`);
      if (open) for (const e of items) out.push(row(e, "sub"));
    }
    $("#event-rows").innerHTML = out.join("") || `<tr><td colspan="4" class="muted">Nothing yet.</td></tr>`;
    $$("#event-rows .grp").forEach((tr) => {
      const toggle = () => {
        const k = tr.dataset.g;
        state.openGroups.has(k) ? state.openGroups.delete(k) : state.openGroups.add(k);
        loadEvents();
      };
      tr.addEventListener("click", toggle);
      tr.addEventListener("keydown", (e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); toggle(); } });
    });
  } catch { /* ignore */ }
}

// ---------- schedule ----------
function ruleRow(key, name, rule) {
  return `<div class="day-row ${rule.mode !== "window" ? "off" : ""}" data-day="${key}">
    <div class="name">${name}</div>
    <select data-f="mode" aria-label="${name} rule">
      <option value="window" ${rule.mode === "window" ? "selected" : ""}>Allowed between</option>
      <option value="all" ${rule.mode === "all" ? "selected" : ""}>Allowed all day</option>
      <option value="none" ${rule.mode === "none" ? "selected" : ""}>Not allowed</option>
    </select>
    <div class="times">
      <input type="time" data-f="start" value="${esc(rule.start)}" aria-label="${name} start">
      <span>to</span>
      <input type="time" data-f="end" value="${esc(rule.end)}" aria-label="${name} end">
      <span class="note"></span>
    </div>
  </div>`;
}
function wireRow(row) {
  const upd = () => {
    const mode = $("[data-f=mode]", row).value;
    row.classList.toggle("off", mode !== "window");
    const s = $("[data-f=start]", row).value, e = $("[data-f=end]", row).value;
    $(".note", row).textContent = mode === "window" && s && e && e <= s ? "(runs past midnight)" : "";
  };
  row.addEventListener("input", upd);
  upd();
}
const readRow = (row) => ({ mode: $("[data-f=mode]", row).value, start: $("[data-f=start]", row).value || "00:00", end: $("[data-f=end]", row).value || "00:00" });

async function loadSettings() {
  const s = await api("/api/settings");
  state.settings = s;
  state.labels = s.event_labels;
  $("#days").innerHTML = DAYS.map(([k, n]) => ruleRow(k, n, s.schedule[k])).join("");
  $$("#days .day-row").forEach(wireRow);
  $("#hol-row").innerHTML = ruleRow("holiday", "Every day", s.holiday);
  wireRow($("#hol-row .day-row"));
  $("#hol-enabled").checked = s.holiday.enabled;
  $("#hol-until").value = s.holiday.until || "";
  holidayUi();

  $("#warnings").value = s.warnings.join(", ");
  $("#grace").value = s.grace_seconds;
  $("#enforce").checked = s.enforcement_enabled;
  $("#ntfy-url").value = s.notify.ntfy_url || "";
  $("#ntfy-token").value = s.notify.ntfy_token || "";
  const skip = new Set(["monitor_started", "server_updated", "settings_changed", "message_sent"]);
  $("#notify-events").innerHTML = Object.entries(s.event_labels).filter(([k]) => !skip.has(k)).map(([k, v]) =>
    `<label><input type="checkbox" value="${k}" ${s.notify.events.includes(k) ? "checked" : ""}> ${esc(v)}</label>`).join("");
  const p = s.pc;
  $("#conn").innerHTML = [
    ["PC", p.name], ["Address", `${p.host || "not set"}:${p.port}`], ["SSH user", p.user || "not set"],
    ["Checks every", p.poll_seconds + " seconds"], ["ARP check (detects SSH being turned off)", p.arp ? "On" : "Off"],
    ["SSH host key", p.host_key], ["Time zone", s.timezone + " (all times on this site)"], ["Dry run", p.dry_run ? "Yes, commands are only logged" : "No"],
  ].map(([k, v]) => `<dt>${esc(k)}</dt><dd>${esc(v)}</dd>`).join("");
  showVersion(s.version);
  loadAgent();
}

// ---------- paired PC (admins only) ----------
async function loadAgent() {
  if (!state.me?.is_admin) return;
  try { state.agent = await api("/api/agents"); } catch { return; }
  renderAgent();
}
function renderAgent() {
  const a = state.agent;
  clearInterval(renderAgent.timer);
  const rows = [];
  if (a.pc) {
    const seen = a.pc.last_checkin ? `Last checked in ${fmtWhen(new Date(a.pc.last_checkin * 1000))}` : "Paired, not checked in yet";
    rows.push(`<p><b>${esc(a.pc.name)}</b> <span class="muted">· ${esc(seen)}</span></p>`,
      `<dl class="kv"><dt>App version</dt><dd>${esc(a.pc.version || "not reported yet")}</dd>` +
      `<dt>Paired</dt><dd>${esc(fmtWhen(new Date(a.pc.paired_at * 1000)))}</dd></dl>`);
  } else {
    rows.push(`<p class="muted">No PC is paired with this hub yet.</p>`);
  }
  if (a.code) {
    rows.push(`<div class="pair-code" aria-label="Pairing code">${esc(a.code.code.slice(0, 3) + " " + a.code.code.slice(3))}</div>`,
      `<p class="small muted">Type this code into PC Monitor on the PC. It works once, and expires in <b id="code-left"></b>.</p>`);
  }
  const buttons = [];
  if (a.code) buttons.push(`<button class="btn" id="code-cancel">Cancel code</button>`);
  else if (a.can_pair) buttons.push(`<button class="btn primary" id="pair-btn">${a.pc ? "Pair again" : "Pair a PC"}</button>`);
  if (a.pc) buttons.push(`<button class="btn danger" id="unpair-btn">Unpair</button>`);
  rows.push(`<div class="btn-row">${buttons.join("")}</div>`);
  rows.push(...(a.problems || []).map((t) => `<div class="banner">${esc(t)}</div>`));
  $("#agent-body").innerHTML = rows.join("");
  $("#agent-hub").innerHTML = [["Hub key fingerprint (SHA-256)", a.fingerprint || "not available"], ["Agent port (HTTPS)", String(a.port)]]
    .map(([k, v]) => `<dt>${esc(k)}</dt><dd class="${k.startsWith("Hub key") ? "mono" : ""}">${esc(v)}</dd>`).join("");

  $("#pair-btn")?.addEventListener("click", () => act(async () => { await api("/api/agents/pairing-code", { method: "POST" }); await loadAgent(); }));
  $("#code-cancel")?.addEventListener("click", () => act(async () => { await api("/api/agents/pairing-code", { method: "DELETE" }); await loadAgent(); }));
  $("#unpair-btn")?.addEventListener("click", () => {
    if (!confirm("Unpair this PC? It can't connect to this hub again until it's paired with a new code.")) return;
    act(async () => { await api(`/api/agents/${a.pc.id}`, { method: "DELETE" }); await loadAgent(); }, "PC unpaired");
  });
  if (a.code || (a.pc && !a.pc.last_checkin)) {
    // Count down the code, and check every few seconds whether the PC has used it, then checked in
    let ticks = 0;
    const tick = () => {
      const left = a.code ? Math.max(0, Math.round(a.code.expires_at - Date.now() / 1000)) : 1;
      const el = $("#code-left");
      if (el) el.textContent = `${Math.floor(left / 60)}:${String(left % 60).padStart(2, "0")}`;
      if (left === 0 || ++ticks % 3 === 0) loadAgent();
    };
    tick();
    renderAgent.timer = setInterval(tick, 1000);
  }
}
// Only admins are sent a version; null means this build doesn't know which it is
function showVersion(v) {
  $("#version").hidden = v === undefined;
  if (!v) return ($("#version").textContent = "Version unknown");
  const day = fmt({ day: "numeric", month: "short", year: "numeric" }).format(new Date(v.date));
  const url = "https://github.com/riddlerrr-dev/PC-Monitor/commit/" + encodeURIComponent(v.commit);
  $("#version").innerHTML = `Version <a href="${url}" target="_blank" rel="noopener">${esc(v.label)}</a> (${esc(day)})`;
}
function holidayUi() {
  const on = $("#hol-enabled").checked;
  $("#hol-state").textContent = on ? "On" : "Off";
  $("#holiday-card").classList.toggle("on", on);
}
$("#hol-enabled").addEventListener("change", holidayUi);
$("#copy-weekdays").addEventListener("click", () => {
  const mon = readRow($('[data-day="mon"]'));
  ["tue", "wed", "thu"].forEach((d) => {
    const row = $(`[data-day="${d}"]`);
    $("[data-f=mode]", row).value = mon.mode;
    $("[data-f=start]", row).value = mon.start;
    $("[data-f=end]", row).value = mon.end;
    row.dispatchEvent(new Event("input"));
  });
});
$("#schedule-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const schedule = {};
  $$("#days .day-row").forEach((r) => (schedule[r.dataset.day] = readRow(r)));
  const holiday = { ...readRow($("#hol-row .day-row")), enabled: $("#hol-enabled").checked, until: $("#hol-until").value || null };
  try {
    await api("/api/schedule", { method: "PUT", body: { schedule, holiday } });
    toast("Schedule saved");
    $("#sched-status").textContent = "Saved " + fmtTime(new Date());
    refreshStatus();
  } catch (ex) { toast(ex.message, true); }
});

$("#settings-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const warnings = $("#warnings").value.split(/[,\s]+/).filter(Boolean).map(Number);
  if (warnings.some((n) => !Number.isInteger(n))) return toast("Warning times must be whole minutes", true);
  const body = {
    warnings, grace_seconds: +$("#grace").value || 0, enforcement_enabled: $("#enforce").checked,
    notify: { ntfy_url: $("#ntfy-url").value, ntfy_token: $("#ntfy-token").value,
              events: $$("#notify-events input:checked").map((i) => i.value) },
  };
  try {
    await api("/api/settings", { method: "PUT", body });
    toast("Settings saved");
    $("#settings-status").textContent = "Saved " + fmtTime(new Date());
    loadSettings();
  } catch (ex) { toast(ex.message, true); }
});
$("#test-notify").addEventListener("click", () => act(async () => {
  $("#settings-form").requestSubmit();
  await new Promise((r) => setTimeout(r, 400));
  await api("/api/test-notification", { method: "POST" });
}, "Test notification sent"));

$("#pw-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const f = new FormData(e.target);
  try {
    await api("/api/me/password", { method: "POST", body: { current: f.get("current"), new: f.get("new") } });
    e.target.reset();
    toast("Password changed");
  } catch (ex) { toast(ex.message, true); }
});

// ---------- users ----------
async function loadUsers() {
  const users = await api("/api/users");
  $("#user-rows").innerHTML = users.map((u) => `<tr>
    <td><b>${esc(u.username)}</b>${u.id === state.me.id ? ' <span class="muted small">(you)</span>' : ""}</td>
    <td>${u.is_admin ? "Admin" : "Member"}</td>
    <td style="text-align:right;white-space:nowrap">
      <button class="link" data-reset="${u.id}" data-name="${esc(u.username)}">Reset password</button>
      ${u.id === state.me.id ? "" : `&nbsp;·&nbsp;<button class="link" style="color:var(--critical)" data-del="${u.id}" data-name="${esc(u.username)}">Remove</button>`}
    </td></tr>`).join("");
  $$("[data-reset]").forEach((b) => b.addEventListener("click", async () => {
    const pw = prompt(`New password for ${b.dataset.name} (at least 8 characters):`);
    if (!pw) return;
    try { await api(`/api/users/${b.dataset.reset}/password`, { method: "POST", body: { password: pw } }); toast("Password reset"); }
    catch (ex) { toast(ex.message, true); }
  }));
  $$("[data-del]").forEach((b) => b.addEventListener("click", async () => {
    if (!confirm(`Remove ${b.dataset.name}?`)) return;
    try { await api(`/api/users/${b.dataset.del}`, { method: "DELETE" }); toast("Removed"); loadUsers(); }
    catch (ex) { toast(ex.message, true); }
  }));
}
$("#user-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const f = new FormData(e.target);
  try {
    await api("/api/users", { method: "POST", body: { username: f.get("username"), password: f.get("password"), is_admin: f.get("is_admin") === "on" } });
    e.target.reset();
    toast("Added");
    loadUsers();
  } catch (ex) { toast(ex.message, true); }
});

// ---------- boot ----------
let timers = [];
async function boot() {
  const me = await api("/api/me");
  if (me.timezone) setZone(me.timezone);
  if (!me.user) return showLogin(me.needs_setup);
  state.me = me.user;
  $("#login-view").hidden = true;
  $("#app-view").hidden = false;
  $("#topbar").hidden = false;
  $("#who-name").textContent = me.user.username;
  $$("[data-admin]").forEach((el) => (el.hidden = !me.user.is_admin));
  loadLanePrefs();
  renderFilters();
  if (!$("#ext-until").value) $("#ext-until").value = localInput(tzAt(0, +parts(new Date()).hour + 1));
  await refreshStatus().catch(() => {});
  const tab = location.hash.slice(1);
  switchTab(["overview", "schedule", "settings", "users"].includes(tab) && (tab !== "users" || me.user.is_admin) ? tab : "overview");
  timers.forEach(clearInterval);
  timers = [
    setInterval(() => { if (!document.hidden && !$("#app-view").hidden) refreshStatus().catch(() => {}); }, 10000),
    setInterval(() => { if (!document.hidden && !$("#tab-overview").hidden) refreshHistory(); }, 60000),
  ];
}
document.addEventListener("visibilitychange", () => { if (!document.hidden && state.me) { refreshStatus().catch(() => {}); refreshHistory(); } });
matchMedia("(prefers-color-scheme: dark)").addEventListener("change", () => { renderFilters(); drawTimeline(); if (state.history) drawDaily(state.history); });
boot();
