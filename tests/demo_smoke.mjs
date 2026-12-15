// Browser check of the built GitHub Pages demo (CI runs this; see .github/workflows/ci.yml).
//   python scripts/build_demo.py /tmp/www/PC-Monitor && python -m http.server -d /tmp/www 8765 &
//   node tests/demo_smoke.mjs http://127.0.0.1:8765/PC-Monitor/
// Served from a sub-folder on purpose: Pages publishes the site at /<repo>/, not at the root.
import { createRequire } from "node:module";

const { chromium } = createRequire(import.meta.url)("playwright");

const url = process.argv[2] || "http://127.0.0.1:8765/PC-Monitor/";
const failures = [];
const check = async (name, fn) => {
  try { console.log(`ok   ${name}${(r => (r ? ` -> ${r}` : ""))(await fn())}`); }
  catch (e) { failures.push(name); console.log(`FAIL ${name}: ${e.message.split("\n")[0]}`); }
};

const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 1280, height: 900 }, locale: "en-GB", timezoneId: "Europe/London" });
const errors = [];
page.on("pageerror", (e) => errors.push(e.message));
page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
page.on("response", (r) => r.status() >= 400 && errors.push(`${r.status()} ${r.url()}`));

// Wait for the web server: it may still be starting when this script runs
for (let i = 0; ; i++) {
  try { await page.goto(url); break; } catch (e) { if (i >= 20) throw e; await page.waitForTimeout(500); }
}
await check("opens signed in, with the demo banner", async () => {
  await page.waitForSelector("#app-view:not([hidden])", { timeout: 10000 });
  await page.waitForSelector(".demo-banner");
});
await check("normal logo, title and home-screen icons, with no TEST banner", async () => {
  const title = await page.title();
  if (title !== "PC Monitor (demo)") throw new Error(`title: ${title}`);
  if (await page.$(".test-banner")) throw new Error("TEST banner shown");
  await page.waitForFunction(() => document.querySelector("img.logo").naturalWidth > 0);
  // Fetched from the page, so a wrong relative path shows up under /PC-Monitor/
  return await page.evaluate(async () => {
    const link = document.querySelector('link[rel="manifest"]').href;
    const manifest = await (await fetch(link)).json();
    const icons = [...document.querySelectorAll('link[rel$="icon"]')].map((l) => l.href)
      .concat(manifest.icons.map((i) => new URL(i.src, link).href));
    for (const src of icons) if (!(await fetch(src)).ok) throw new Error(`missing ${src}`);
    return `${manifest.name}, ${icons.length} icons`;
  });
});
await check("status card shows the PC", async () => {
  await page.waitForFunction(() => /^(On|Off)/.test(document.querySelector("#status-label").textContent), null, { timeout: 10000 });
  return `${await page.textContent("#status-label")} · ${await page.textContent("#status-summary")}`;
});
await check("graph has its three event rows and history", async () => {
  await page.click('[data-range="7d"]');
  // Wait for the 7-day data to be drawn, not a fixed time: CI machines can be slow
  await page.waitForFunction(() => document.querySelector("#tiles")?.textContent.includes("last 7 days"), null, { timeout: 10000 });
  const lanes = await page.$$eval("#timeline .lane-label", (l) => l.map((x) => x.textContent).join(","));
  const markers = await page.$$eval("#timeline .mk", (m) => m.length);
  if (lanes !== "Power,Enforcement,Changes,System,Messages" || markers < 5) throw new Error(`${lanes}, ${markers} markers`);
  return `${markers} markers`;
});
await check("event log has grouped rows", async () => {
  await page.waitForSelector("#event-rows tr.grp", { timeout: 10000 });  // loads just after the graph
  const n = await page.$$eval("#event-rows tr.grp", (r) => r.length);
  if (!n) throw new Error("no grouped rows");
  return `${n} groups`;
});
await check("block and unblock", async () => {
  await page.click("#block-btn");
  await page.waitForFunction(() => document.querySelector("#block-btn").getAttribute("aria-pressed") === "true");
  await page.click("#block-btn");
  await page.waitForFunction(() => document.querySelector("#block-btn").getAttribute("aria-pressed") === "false");
});
await check("drag to zoom", async () => {
  const bb = await (await page.$("#timeline")).boundingBox();
  await page.mouse.move(bb.x + bb.width * 0.6, bb.y + 40);
  await page.mouse.down();
  await page.mouse.move(bb.x + bb.width * 0.7, bb.y + 40, { steps: 4 });
  await page.mouse.up();
  await page.waitForSelector("#zoom-bar:not([hidden])");
  return await page.textContent("#zoom-label");
});
await check("schedule saves", async () => {
  await page.click('[data-tab="schedule"]');
  await page.waitForSelector("#days .day-row");
  await page.click('#schedule-form button[type="submit"]');
  await page.waitForFunction(() => document.querySelector("#sched-status").textContent.startsWith("Saved"));
});
await check("admin sees the running version in Settings", async () => {
  await page.click('[data-tab="settings"]');
  await page.waitForSelector('#version a[href*="/commit/"]');
  return await page.textContent("#version");
});
await check("admin unpairs and pairs the PC in Settings", async () => {
  await page.waitForFunction(() => document.querySelector("#agent-body")?.textContent.includes("0.1.0"));
  const fingerprint = await page.textContent("#agent-hub");
  if (!/[0-9A-F]{4} [0-9A-F]{4}/.test(fingerprint)) throw new Error(`no fingerprint: ${fingerprint}`);
  page.once("dialog", (d) => d.accept());
  await page.click("#unpair-btn");
  await page.waitForSelector("#pair-btn");
  await page.click("#pair-btn");
  await page.waitForFunction(() => /^\d{3} \d{3}$/.test(document.querySelector(".pair-code")?.textContent || ""));
  const code = await page.textContent(".pair-code");
  // The demo's pretend PC uses the code after a few seconds; the card notices by itself
  await page.waitForFunction(() => document.querySelector("#agent-body").textContent.includes("Last checked in"), null, { timeout: 30000 });
  return `paired with code ${code}`;
});
await check("viewing as a parent hides the System row and Users tab", async () => {
  await page.click('[data-tab="overview"]');
  await page.click('.demo-banner [data-as="2"]');
  await page.waitForTimeout(1200);
  const chips = await page.$$eval("#filters .filter", (c) => c.map((x) => x.textContent).join(","));
  const usersTab = await page.isHidden('[data-tab="users"]');
  const who = await page.textContent("#who-name");
  const agentCard = await page.isHidden("#agent-card");
  if (chips.includes("System") || !usersTab || !agentCard || who !== "mum") throw new Error(`${chips} / users tab hidden: ${usersTab} / paired PC card hidden: ${agentCard} / ${who}`);
  return `signed in as ${who}`;
});
await check("no errors on the page", async () => {
  if (errors.length) throw new Error(errors.join(" | "));
});

await browser.close();
if (failures.length) {
  console.log(`\n${failures.length} check(s) failed`);
  process.exit(1);
}
console.log("\nDemo OK");
