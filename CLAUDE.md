# CLAUDE.md

Guidance for Claude Code when working in this repository. The README covers setup and features for users;
this file covers how to work on the code and the decisions behind it.

## What this is

PC Monitor is a self-hosted web app that watches a Windows PC, keeps a history of when it was on, and enforces
allowed hours: per-day schedules, holiday mode, a Block button, staged warnings, extra time, tamper alerts,
messages to the PC, separate logins, and phone alerts through ntfy. It started as a tool for one family PC (a
teenager's) and is now being shaped into a product other families can set up easily.

- **Today:** a FastAPI app in Docker that controls the PC over SSH and checks it is on with ARP.
- **Next:** see the **Roadmap** in `README.md`. The current work is the GitHub milestone
  **M1: Windows agent replaces SSH** (issues #13–#20): a Windows service (the "agent") on the child's PC replaces
  SSH, keeps enforcing offline, and the child becomes a standard user who can't stop it.
  The detailed product plan is a sheet the owner keeps; ask for it if a task needs more than the issues and
  roadmap say.

## Tech stack

- **Hub (settled):** Python 3.13, FastAPI, SQLite, paramiko, managed with uv; front end in plain HTML, CSS and
  JavaScript with no build step or framework (Chart.js only for the bar chart); Docker for deployment. Stick to
  this. Don't add a framework, database or major dependency without asking.
- **Agent (settled, `docs/decisions/0001-windows-agent.md`):** C#/.NET 10 (LTS), published as Native AOT, in
  `agent/`. Win32 calls use `LibraryImport`; packages come only from nuget.org and are locked. Trim and AOT warnings
  are errors. Don't add a package without asking. Never use WinForms or WPF in the service.

## Principles (product decisions; don't change without asking)

- **No snooping.** It controls *when* the PC is used, never what is on it: no screenshots, screen previews,
  keylogging, or browsing history. If program monitoring is ever added, the child-facing "what PC Monitor can
  and can't see" page must be generated from what is actually collected.
- **No cloud.** Nothing is hosted by the author; customer data stays in their home. Remote access is through the
  customer's own tools (e.g. Tailscale, Home Assistant).
- **Fair to the child.** The child can see the rules, ask for more time, and see what is monitored.
- **Can't be switched off silently.** The child should be able to do anything on their own PC except stop
  enforcement unnoticed. The planned model is a standard Windows account plus an "ask to run as admin" helper,
  not network blocking (the only network lock kept is an optional one for routers with an API).
- **System events are admin-only.** Non-admin users (e.g. parents who aren't technical) never see the System
  row or SSH/server problems; the API filters them out, not just the UI.

## Commands

Dependencies are managed with **uv, never pip**. Python 3.13.

```bash
uv sync                      # install, including dev tools
uv run ruff format .         # format
uv run ruff check .          # lint
uv run mypy                  # strict type check
uv run pytest                # Python tests
sh tests/run_tz_tests.sh     # Node date and graph tests in five device time zones
python scripts/build_demo.py /tmp/www/PC-Monitor && python -m http.server -d /tmp/www 8765 &
node tests/demo_smoke.mjs http://127.0.0.1:8765/PC-Monitor/   # browser check of the demo (needs Playwright)
```

The Windows agent (in `agent/`; .NET 10 SDK). These only build and test: never run or install the agent on this
machine.

```bash
cd agent
dotnet restore --locked-mode
dotnet format --verify-no-changes
dotnet build -c Release
dotnet test -c Release
pwsh scripts/publish-modes.ps1 -Out ../agent-out -Modes single-file-trimmed   # Native AOT needs the C++ tools CI has
```

Run the app against fake data without a PC: see "Preview with fake data" in the README (`DRY_RUN=true`).

## Workflow

- `main` is protected. Work on a branch (`feat/…`, `fix/…`, `docs/…`, `refactor/…`), open a pull request, and
  the owner **squash-merges** it. Never push to `main`.
- Commit messages and PR titles use **Conventional Commits** in a professional tone, e.g.
  `feat: messages row and log entries for sent messages`. The PR title becomes the squash commit.
- Before opening a PR, everything CI runs must pass: ruff format and check, mypy, pytest, the time-zone tests,
  the demo build and smoke test. CI also builds the Docker image. These are required checks. The Windows agent
  job (format, build, unit tests and publish, on a Windows runner) must pass too.
- Never commit `.env`, `.env.test`, `data/`, `demo-data/`, `test-data/`, keys or real passwords.
- Anything that acts on the real PC is tried with `DRY_RUN=true` first.
- There is deliberately **no LICENSE file** (all rights reserved by default). Don't add one; licensing is an open
  decision for the owner.

## Working on an issue

Planning happens with the owner outside this repo; the result is written into GitHub issues. Read the issue
(`gh issue view <number>`) before starting, and treat it as the spec.

- Each issue has **Why**, **What** and **Done when** sections. The work is finished only when every "Done when"
  item is met, including the checks on the test laptop. Say plainly which items you could not verify and why.
- Don't start an issue whose **Depends on** issues aren't closed, unless the owner says so.
- **One issue per branch and PR.** Name the branch after it (e.g. `feat/15-pairing`) and put `Closes #15` in the PR
  description, with a short summary and how it was tested.
- Stay in scope. If the issue is wrong, unclear or missing something, stop and say so (or note it in the PR)
  rather than quietly doing something different. Note follow-up ideas in the PR; don't build them.
- Before the first code change, outline the plan to the owner and wait for their go-ahead.
- Decisions with lasting effects (language, protocol, storage, security) are recorded in `docs/decisions/`, one
  short numbered file each (`0001-windows-agent.md`): context, options, decision, consequences.
- Issue types: **Feature**, **Task** or **Bug**. Labels: `hub`, `agent`, `installer`, `security`, `docs`.

## Test setup (read before running anything on Windows)

The machine running Claude Code is the owner's everyday PC and is **only for writing and building code**.
[docs/testing.md](docs/testing.md) explains how the test laptop and test hub are set up, used and reset.

- **Never install, register or run the PC Monitor service, tray app or installer on this machine**, and never create,
  change or demote Windows accounts here.
- On this machine, Python packages (via uv), Node.js and Playwright's test browser may be used for the automated
  checks. Install npm packages only inside the repo or a temporary folder, never in the home folder. Ask before
  installing any other software.
- **Test PC:** a spare laptop with two Windows 11 installs side by side: Pro (`pc-monitor-test-pro`, reached with
  `ssh test-pc-pro`) and Home (`pc-monitor-test-home`, reached with `ssh test-pc-home`). One runs at a time, and the
  test hub pairs with one at a time. Copy builds there and run installs and tests over SSH. Each has an `Admin` account for this and a throwaway
  `Child` account, which is the only account that may be demoted, locked out or graduated. Ask the owner to make a
  restore point before the first install of a new build. The agent enforces, so it can shut the laptop down.
- **Test hub:** a separate Docker instance on the owner's Docker box (`docker-compose.test.yml`), on port **8081**,
  with its own data folder (`test-data/`) and its own ntfy topic, pointed only at the test PC.
- **Off-limits:** the real hub and the real child's PC. Never connect to, change or send commands or messages to
  them, even in dry-run mode.

## Architecture

```
app/main.py      create_app() factory; routes on an APIRouter("/api"); Services and CurrentUser dependencies
app/serve.py     python -m app.serve: the web server and the agent's HTTPS server in one process (one monitor)
app/agents.py    AgentHub: pairing codes, tokens, the check-in plan, agent events and command acks
app/agent_api.py The agent API (/agent/v1, Bearer tokens, no cookies), only on AGENT_PORT; 0002-agent-api.md
app/hubkey.py    The hub's TLS key (never replaced) and certificate; agents pin its SPKI SHA-256
app/monitor.py   Monitor: the background loop (checks, warnings, shutdowns, reboot detection, alerts)
app/state.py     Typed monitor state: EnforcementSession, PendingShutdown, ConnectionHealth
app/policy.py    Pure scheduling rules returning a Decision; no I/O
app/pc.py        WindowsPC (paramiko) behind the PCClient protocol; ARP check; message sending
app/db.py        Database (SQLite, WAL); EVENT_TYPES, EVENT_CATEGORIES, SYSTEM_EVENTS
app/config.py    Frozen Config dataclass from the environment
app/version.py   The commit the image was built from (stamped by the Dockerfile); logs "Server updated"
app/static/      Plain JavaScript, no build step: app.js, tz.js (PCTZ), timeline.js (PCTL), style.css
demo/demo-api.js Pretend server for the GitHub Pages demo

agent/src/PCMonitor.Agent/    The Windows agent (C#, Native AOT; #16, #17): AgentWorker.cs (the one main loop: pair, check
                              in, verify the folder, enforce, send events), DataFolder.cs (locks C:\ProgramData\PCMonitor),
                              StateStore.cs (atomic saves) and FileTrust.cs (the owner rule), HubClient.cs (pinned TLS),
                              Plan.cs (plan check; PlanChanges), TrustedClock.cs (the time the agent trusts),
                              AllowedTimes.cs (plan windows, then the weekly backup), Enforcer.cs (warnings, countdown,
                              shutdown; a port of monitor.py), Power.cs (shutdown and messages), EventQueue.cs (events
                              and shown messages), Backoff.cs, FileLog.cs and SafeEventLog.cs (logs that never throw),
                              Wake.cs (resume and network), ScreenWatch.cs (Modern Standby: waking is the screen
                              coming on), LoopWatchdog.cs (restarts a stuck service), Sessions.cs (SessionPicker),
                              Native/ (Win32 calls)
agent/tests/                  xUnit tests; fixtures/plan.json and fixtures/policy-cases.json are written by the hub's
                              tests (test_agent_plan_fixture.py, test_agent_policy_cases.py)
agent/scripts/                publish-modes.ps1 (CI); verify-build, install-agent, uninstall-agent and pair.ps1 (test
                              laptop only)
```

- **Dependency injection.** Everything is built in `create_app()` and passed in. The monitor gets its config,
  database, PC client, notifier and clock, which is how tests simulate a whole evening with `tests/fakes.py`
  (`World`, `FakePC`, `Clock`). Keep new code injectable; no module-level globals (the login rate limiter is
  per-app for this reason).
- **Scheduling rules stay pure** in `policy.py` and are tested directly.
- **The agent (M1) never reimplements the rules.** The hub sends it a precomputed list of allowed time windows for
  about the next 4 weeks plus pending commands, and the agent only follows them, so the rules live in one place.
  The only rules on the agent are the small weekly backup it uses if the list runs out while offline. The details
  are in `docs/decisions/0001-windows-agent.md` and `0004-agent-enforcement.md`.
- **The agent never trusts the PC's clock.** Enforcement, warnings and event times use `TrustedClock` (the hub's time
  moved on by a counter that clock changes don't affect); its own timers use `TimeProvider` timestamps, never the clock.
- **The agent's data folder is never trusted** unless the agent locked it down itself; links are never followed, and a
  failed lockdown never stops the service (`docs/decisions/0003-agent-local-state.md`). Every file it reads must pass
  the owner rule (a real file, one name, owned by SYSTEM or Administrators; `FileTrust`), and every file it writes
  gets the locked permissions explicitly. The agent never logs the token, a pairing code or a reply.
- **The shared sample plan** `agent/tests/PCMonitor.Agent.Tests/fixtures/plan.json` is checked against the hub by
  `tests/test_agent_plan_fixture.py`. After a deliberate change to the plan, regenerate it with
  `UPDATE_PLAN_FIXTURE=1 uv run pytest tests/test_agent_plan_fixture.py`.
- **The shared policy cases** `fixtures/policy-cases.json` (times, whether each is allowed, why, and the deadline, from
  `policy.py`) are what the agent's backup and window lookup are tested against. After a deliberate change to the
  rules, regenerate them with `UPDATE_POLICY_CASES=1 uv run pytest tests/test_agent_policy_cases.py`.
- Routes that call `monitor.poke()` stay `async` (thread-safety). Blocking PC calls go through
  `asyncio.to_thread`.
- **Every call to the PC or over the network must have a time limit.** One call that waits for ever froze the
  monitor (issue #23). In the monitor, PC calls go through `Monitor._pc()` / `_command()`, which give up after
  `pc_call_timeout`; a watchdog alerts admins and fails `/api/health` if checks stop finishing.
- **CSRF:** state-changing requests need the header `X-Requested-With: pcmonitor`; the front end's `api()` adds it.
  The agent API is a separate app with no session middleware: agents use only `Authorization: Bearer`, and the web
  app never accepts it.
- **SSH:** strict host-key checking (RejectPolicy) unless `SSH_TRUST_FIRST_USE=true`. Each command is sent
  separately so it works whether the PC's default shell is cmd.exe or PowerShell. A real login check (`whoami`)
  runs every `AUTH_CHECK_SECONDS`, not just a port check.
- **Messages:** `msg *` first; on Windows Home (no `msg`) a scheduled task "PC Monitor message" is created over SSH
  with `powershell -EncodedCommand` and re-registered with `-Force` each time. Commands are checked against
  cmd.exe's 8191-character limit. A message is logged as `message_sent` only once it has really been shown.

## Front end and the graph

- **Times are always shown in the server's time zone** (`PCTZ` in `tz.js`), never the browser's, and must be
  right across DST changes (the repeated and skipped hours). `tests/tz.test.mjs` and `timeline.test.mjs` run in
  five time zones; add cases there for anything date-related.
- The power graph is SVG with event rows (`PCTL.LANES`): Enforcement, Changes, System (admins only) and Messages.
  Nearby markers cluster with a count; details show in the panel under the graph; drag or pinch to zoom; a day
  in the hours-per-day chart zooms to it. Chart.js is used only for that bar chart.
- Colours: enforcement `#eb6834`, changes `#6250d6`, system `#d03b3b`, messages `#1d9e75`, on `#2a78d6`,
  on-but-no-SSH `#fab219`. They were checked with a palette validator; rows are always labelled, and message
  markers use a different shape as a second cue.
- `refreshHistory()` ignores stale responses so an older request can't overwrite a newer range.

## Adding or changing an event type

1. Add it to `EVENT_TYPES` and `EVENT_CATEGORIES` in `app/db.py`. The category `system` makes it admin-only, as
   `SYSTEM_EVENTS` is built from the categories.
2. Mirror it in `demo/demo-api.js` between the `/*EVENT_TYPES*/ … /*END*/` markers. `tests/test_demo.py` fails if
   they drift.
3. If it needs a new row, add it to `PCTL.LANES` and `LANE_COLOR`, and update the lane checks in
   `tests/timeline.test.mjs` and `tests/demo_smoke.mjs`.

## Tests

- Each Python test gets a fresh in-memory database (`tests/conftest.py`); never touch a real `data/` folder.
- Use the fakes for the PC and the clock rather than mocking internals.
- In the browser smoke test, wait for a condition (`waitForFunction` / `waitForSelector`), never a fixed
  timeout. CI machines are slow, and fixed waits made it flaky before.

## Style

- UK English in the UI, docs and messages, in plain words a non-technical parent understands.
- ruff with a 120-character line length; mypy strict, no untyped definitions.
- Keep the front end free of build steps and frameworks; vendored libraries live in `app/static/vendor/`.
- When the README describes behaviour you change, update it in the same PR. Screenshots in `docs/` are taken
  from the demo build with the banner removed.
