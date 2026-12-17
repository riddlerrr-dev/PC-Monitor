# PC Monitor

[![CI](https://github.com/riddlerrr-dev/PC-Monitor/actions/workflows/ci.yml/badge.svg)](https://github.com/riddlerrr-dev/PC-Monitor/actions/workflows/ci.yml)

**[Try the live demo](https://riddlerrr-dev.github.io/PC-Monitor/)**: it runs in your browser with made-up data, so
there's nothing to install. Switch between the admin and parent views in the banner at the top.

A small self-hosted website that watches a Windows PC, keeps a history of when it was on, and shuts it down outside the allowed hours.

## Why I built this

I wanted a reliable way to manage a Windows PC's permitted usage hours remotely, without manually checking whether it was running or repeatedly intervening to shut it down.

What started as a scheduling requirement grew into a self-hosted monitoring and automation application with configurable rules, remote actions, notifications and an audit history.

I used Claude to help turn my requirements into a working application, testing the results and refining the behaviour through multiple iterations.

## Screenshots

The overview: current status, quick controls, and the power-history graph. Events sit in rows under the chart, and
repeats merge into one marker with a count.

![Overview page with status, controls and power-history graph](docs/dashboard.png)

Per-day allowed hours, with a holiday mode that overrides them.

![Schedule page with per-day hours and holiday mode](docs/schedule.png)

Back-to-back events collapse into one row in the event log, which expands to show each one.

![Event log with a run of shutdowns grouped and expanded](docs/event-log.png)

<img src="docs/mobile.png" alt="Overview page on a phone in dark mode" width="300">

These were taken in demo mode with made-up history (see [Preview with fake data](#files-and-data)).

## Features


- **Per-day allowed hours.** Each day can have a time window (it can run past midnight), be allowed all day, or not be allowed at all.
- **Holiday mode.** One set of hours replaces every day until an end date you choose, then switches itself off.
- **Block button.** While blocked, the PC is shut down whenever it's switched on. A block can last until you lift it, for an hour, until 07:00 tomorrow, or until a time you pick.
- **Extra time.** Add 15 or 30 minutes, an hour, or allow it until a set time.
- **Staged warnings.** By default it warns 15, 5 and 1 minute before the cut-off. Each warning also schedules the shutdown *on the PC itself*, so it still happens if this server goes offline.
- **Switched back on outside hours.** The first time, it gets a short countdown (60 seconds by default). After that it's shut down immediately, and you're notified.
- **Tamper alert.** If the PC is on the network but SSH stops answering (the service was stopped, the firewall blocks it, and so on), you get an alert.
- **History.** A power-history graph with the events underneath in rows: **Enforcement** (warnings, shutdowns,
  turned on out of hours), **Changes** (who changed what), **System** (SSH and server problems, shown to admins
  only), and **Messages** (what was sent to the PC, and by whom). Markers too close together merge into one with a count. Hover or tap for details in the panel below the
  graph. **Drag across it to zoom in** (pinch on a phone), or click a day in the hours-per-day chart. Each row can be
  switched off, and the choice is remembered.
- **Event log** in which back-to-back events collapse into one expandable row, such as a run of shutdown attempts.
- **Separate logins** for each person, with admins who can add and remove people.
- **Phone alerts** through [ntfy](https://ntfy.sh), which has free iOS and Android apps.

## Roadmap

Today, PC Monitor is a self-hosted Docker app for people comfortable setting up SSH. The goal is something any family
can set up in a few minutes, built on four principles:

- **No cloud.** It runs on a box in your home, and your data stays there.
- **No snooping.** It controls *when* the PC is used, not what's on the screen.
- **Fair to the child.** They can see the rules, ask for more time, and see exactly what it can and can't see.
- **Can't be switched off silently.** Anything that stops it is detected and reported.

### Phase 1: a proper Windows app

Replace SSH with a small Windows service and tray app.

- [ ] A Windows service that enforces the schedule, even with no network
- [ ] Pairing with a 6-digit code, after which the PC only takes commands from its own hub
- [ ] A tray app showing that the PC is managed, today's hours and the time left
- [ ] Offline protection: a clock tamper check, running in Safe Mode, and events reported once back online
- [ ] "Waiting for PC" in the dashboard for changes made while it's offline

### Phase 2: accounts and permissions

- [ ] The installer picks the child's account (or creates one), sets up a parent admin account, and makes the child a
  standard user
- [ ] A generated admin password that parents can view after re-entering their own, changed after each view, with a
  printable recovery sheet
- [ ] "Ask to run as admin": installers from trusted publishers are approved automatically, anything else goes to the
  parents
- [ ] Permissions instead of a single admin role, so parents can see the admin password without the system warnings

### Phase 3: the child's side

- [ ] An "Ask for more time" button
- [ ] A daily "finishing up" extension, with its length set by the parents
- [ ] A "What PC Monitor can and can't see" page
- [ ] Daily limits on signed-in time or active time

### Phase 4: families

- [ ] More than one PC or child
- [ ] A weekly summary for parents (hours only, no apps or sites)
- [ ] A "Test it" button that checks everything works
- [ ] Installable on a phone's home screen
- [ ] Graduation: one button removes everything and gives the child back their admin rights

### Phase 5: easy setup

- [ ] A Raspberry Pi image with a setup wizard
- [ ] A Home Assistant add-on
- [ ] Remote access through Tailscale
- [ ] Automatic updates
- [ ] Encrypted backups to your own Google Drive or OneDrive
- [ ] Optional: blocking at the router, for supported routers (UniFi, OpenWrt, Firewalla)
- [ ] A signed installer, and a licence, ahead of a public release

The order may change as things are built.

## How I used AI

I used Claude extensively throughout development to generate and refine the application's Python backend, web interface and automation logic.

My contribution was defining the requirements, specifying the intended behaviour, testing the application, identifying issues and directing improvements through iterative prompts.

AI made it possible for me to create a much more complete application than I could have built independently at the time. The project also reinforced the importance of validating AI-generated code, particularly when it controls real devices and performs automated actions.

---

## 1. Prepare the Windows PC

The PC needs Windows' built-in **OpenSSH Server** installed and running (Settings → System → Optional features → OpenSSH Server).

**a) Fixed IP.** In your router, add a DHCP reservation so the PC always gets the same IP address.

**b) Make sure SSH starts with Windows.** In an admin PowerShell:

```powershell
Set-Service sshd -StartupType Automatic
Start-Service sshd
```

**c) Set up an SSH key for the server.** Do this on the Docker machine, inside the project folder:

```bash
mkdir -p data/ssh
ssh-keygen -t ed25519 -f data/ssh/id_ed25519 -N "" -C pc-monitor
cat data/ssh/id_ed25519.pub
```

Copy the line it prints. On the PC, open **PowerShell as administrator**. If the SSH account is an administrator (it needs to be, to run `shutdown`), Windows only reads keys from this one file:

```powershell
Add-Content -Force -Path "$env:ProgramData\ssh\administrators_authorized_keys" -Value 'ssh-ed25519 AAAA...paste... pc-monitor'
icacls.exe "$env:ProgramData\ssh\administrators_authorized_keys" /inheritance:r /grant "Administrators:F" /grant "SYSTEM:F"
```

**d) Test it** from the Docker machine:

```bash
ssh -i data/ssh/id_ed25519 youradminuser@192.168.1.50 whoami
```

If you'd rather use a password, set `PC_SSH_PASSWORD` in `.env` instead. A key is safer.

**e) Save the PC's host key.** The server only talks to the PC if its SSH host key matches one you've saved, so another device that takes over the PC's IP address can't pretend to be it. On the Docker machine:

```bash
ssh-keyscan -t ed25519 192.168.1.50 > data/known_hosts
ssh-keygen -lf data/known_hosts
```

Then on the PC, in PowerShell:

```powershell
ssh-keygen -lf C:\ProgramData\ssh\ssh_host_ed25519_key.pub
```

The two `SHA256:...` fingerprints must be identical. If they aren't, delete `data/known_hosts` and find out what's answering at that IP before going further. If SSH uses a port other than 22, add `-p <port>` to `ssh-keyscan`.

If Windows is ever reinstalled, the PC gets a new host key. The site will then show a "host key has CHANGED" error until you repeat this step. (If you'd rather skip this step, `SSH_TRUST_FIRST_USE=true` accepts whatever key answers first. It's easier, but less safe.)

## 2. Run it on the Docker machine

```bash
cp .env.example .env
nano .env                    # PC_HOST, PC_SSH_USER, ADMIN_USERNAME/ADMIN_PASSWORD
docker compose up -d --build
docker compose logs -f       # watch it start
```

Open `http://<docker-machine-ip>:8080` and sign in with the admin details from `.env`. If you left `ADMIN_PASSWORD` blank, the first visit asks you to create the admin account. Then:

1. **Users tab:** add an account for each parent (tick *Admin* if they should be able to manage accounts).
2. **Schedule tab:** set each day's hours.
3. **Settings tab:** set the warning times, then add notifications (below).

**Test it on the real PC before relying on it.** The automated tests use a simulated PC, so these checks are the first time real SSH and Windows are involved:

1. Start with `DRY_RUN=true`. The site monitors and logs what it *would* send, without sending it. Leave it for an evening and check the graph and log match what really happened.
2. Set `DRY_RUN=false` and turn **Enforcement** off in Settings. The status card should say SSH is working, and Settings → Connection should show the host key as "saved".
3. While you're in the room, press **Shut down now**. It should show a 60-second notice, then shut down.
4. Turn Enforcement on. Give extra time, wait for a warning, and check the notice appears on the PC. Then press **Block** and check it shuts down within about a minute.
5. Stop the server, restart the PC, then start the server again. The log should say the PC was restarted and the warnings were scheduled again.

**On your phone:** open the site, then use **Share → Add to Home Screen** (iPhone) or **Add to Home screen** (Android) to get a PC Monitor icon. If you already had a bookmark, delete it and add it again to get the new icon.

**Running a second copy**, such as a test hub? Set `INSTANCE_LABEL` (for example `TEST`, up to 20 characters) in its settings. Every page then has a yellow "TEST hub, not the real one" banner, the title and home-screen name start with the label, and the icons have yellow tape across them. Leave it empty on your real hub.

The compose file uses `network_mode: host` so the ARP check can see the PC on your network. If port 8080 is already used on that machine, change `PORT` in `.env`. The hub also listens on port **8443** (`AGENT_PORT`), over HTTPS, for the PC Monitor app on the PC (see below). If that port is taken, the dashboard and enforcement keep working and admins see a warning.

## 3. Phone notifications (ntfy)

1. Install **ntfy** from the App Store or Play Store.
2. Subscribe to a topic with a long random name, e.g. `pcmonitor-k3j9x2q7v8`. Anyone who knows the name can read the alerts on the public server, so keep it unguessable.
3. In **Settings → Phone notifications**, paste `https://ntfy.sh/pcmonitor-k3j9x2q7v8`, choose which events notify you, and press **Send test notification**.
4. The parents subscribe to the same topic on their phones.

You can also run your own ntfy server in Docker and add an access token.

## 4. Using it away from home

**Don't port-forward this to the internet.** Whatever runs this site holds a key that can shut down a PC on your network. To use it from outside the house, connect to your home network over a VPN first (WireGuard, Tailscale, or UniFi Teleport once you have the UDM). If you put it behind an HTTPS reverse proxy, set `COOKIE_SECURE=true`.

## 5. Pairing the PC Monitor app

The PC Monitor app for Windows is being built (see the Roadmap). It will replace SSH and keep enforcing the schedule
when the PC is offline. The hub's side is ready. On the PC, the app's service pairs, checks in, and enforces the
allowed times itself, with or without the network: warnings, the countdown, shutdown and messages. Until the
installer is ready it is only installed on a test laptop ([docs/testing.md](docs/testing.md)); your PC is still
controlled over SSH:

1. In **Settings → Paired PC** (admins only), press **Pair a PC**. A 6-digit code appears. It works once, lasts 10
   minutes, and is cancelled after 5 wrong tries.
2. Type the code into PC Monitor on the PC. From then on the PC talks only to this hub, and the hub only to that PC.
3. The card shows the app's version and when it last checked in. **Unpair** stops that PC's access straight away.

How it works, briefly (the details are in [docs/decisions/0002-agent-api.md](docs/decisions/0002-agent-api.md)):

- The app connects to the hub over **HTTPS on port 8443** (`AGENT_PORT`). The dashboard's own port never handles
  the app's credentials.
- On first start the hub makes its own key and certificate in `data/agent-tls/`. When the app pairs, it remembers
  that key and from then on refuses any other hub. Admins can see the key's fingerprint in Settings.
- Each paired PC gets its own secret, which the hub stores only as a hash.
- When it checks in, the app gets the allowed times for the next four weeks (with Block and extra time already
  taken into account), the warning settings, a weekly backup schedule for when it can't reach the hub, and any
  messages to show. It reports events such as warnings and shutdowns, including ones from while it was offline,
  which the event log marks "reported late".
- The app doesn't trust the PC's own clock. It counts on from the hub's time, so changing the clock doesn't give extra
  time. If the clock was set back while the PC was off (or the clock battery is flat), the PC counts as outside its
  allowed hours until it reaches the hub, and the log shows "PC clock was wrong". Details are in
  [docs/decisions/0004-agent-enforcement.md](docs/decisions/0004-agent-enforcement.md).
- Only these things are sent to the PC: never the ntfy settings or who changed what.

**Back up the `data/` folder.** It holds the hub's key. If it's lost, the hub makes a new key and every PC has to be
paired again.

---

## How the enforcement works

The server checks the PC every 30 seconds (`POLL_SECONDS`).

| Situation | What happens |
|---|---|
| Allowed, 15/5/1 min before the end | Warning appears on the PC, and Windows' own shutdown timer is set for the cut-off |
| Cut-off reached | Windows shuts down on its timer. If it's still on 45 seconds later (e.g. someone ran `shutdown /a`), it's shut down immediately |
| Switched on outside allowed hours, or while blocked | First time: 60-second countdown (configurable). Still on, or back on: immediate shutdown. A "Turned on outside allowed time" alert is sent |
| Extra time given or unblocked while a shutdown is pending | The pending shutdown is cancelled |
| On the network but SSH not answering for about 2 minutes | "On, but SSH not responding" alert, and an amber band on the graph |
| SSH answers but logging in fails (key removed, account changed) | Same alert, saying the login failed. A real login is tested every 5 minutes (`AUTH_CHECK_SECONDS`) and whenever the PC comes on |
| A shutdown command fails | Retried at the next check (30 seconds), with one alert per run of failures rather than one every time |
| The PC switches off in the middle of a command | The command gives up after 30 seconds and counts as failed, so the next check carries on as normal |
| The server stops checking the PC for a few minutes | One "Monitor not responding" alert (in the System row, so admins only). The dashboard says so instead of showing the last status as current, and Docker marks the container unhealthy. Restarting the server fixes it |
| Blocked while the normal end-of-day timer is already counting down | The block takes over straight away with its own 60-second countdown, rather than waiting for the old timer |
| PC restarted while the server was offline | Spotted from Windows' boot time when the server reconnects. The old timer record is dropped and warnings are scheduled again |
| Enforcement paused while a shutdown is scheduled | The scheduled shutdown is cancelled. If SSH is down at that moment, the site warns you and keeps trying until it works. A manual **Shut down now** isn't cancelled |

**If someone cancels a shutdown on the PC** (`shutdown /a`): Windows can't be asked whether a shutdown is scheduled without cancelling it, so the site can't see the cancel. Instead, it waits a short safety window and then shuts down again if the PC is still on. That's 45 seconds after the cut-off, or about 2½ minutes after a block or out-of-hours countdown. A manual **Shut down now** isn't replaced by automatic enforcement while it's counting down.

Scheduled shutdowns and warnings already sent are saved in the database, so restarting the container doesn't lose track of them. All times on the site are shown in the server's `TZ`, whatever time zone your phone is set to.

Warnings use `shutdown /s /t <seconds> /c "<message>"`, which shows a Windows notification on every edition.

**Send a message** uses `msg *` on Windows Pro and Education. Windows Home doesn't have `msg`, so there the site
creates a scheduled task called "PC Monitor message" and starts it to show the pop-up. SSH commands run in a hidden
background session, but a task assigned to the Users group runs on the screen of whoever is signed in. No setup is
needed: the task is created (or re-created, if deleted) each time a message is sent. Sent messages are logged
with who sent them and appear in the graph's Messages row. A full-screen game may hide the
pop-up until it's minimised.

## Limits: if the PC's user is an administrator

With an administrator account, the person using the PC can stop the SSH service, block it in the firewall, delete the key, or change the PC's IP. Most of this gets **detected**: the ARP check still sees the PC on the network, so you get the tamper alert. They can still **get round** it, though. Changing the PC's IP or MAC address, or using a different network, would make it look "off".

The real fix is to make their everyday Windows account a **standard user**. Keep a separate admin account (the one SSH logs in to) that they don't have the password for. They can then no longer change SSH, the firewall or the key.

Sleep and hibernate show as "off" on the graph, because a sleeping PC doesn't answer.

---

## Project structure

```
app/
  main.py        Web API (FastAPI): routes, logins, app factory
  serve.py       Runs the dashboard and the agent's HTTPS port in one process (what the Docker image runs)
  agents.py      The hub's side of the PC Monitor app: pairing codes, tokens, the plan sent at check-in
  agent_api.py   The app's API, served only on the agent port
  hubkey.py      The hub's key and certificate for the agent port
  ratelimit.py   Counting failed logins and pairing tries
  monitor.py     Background loop: checks the PC, sends warnings and shutdowns
  state.py       The monitor's state as typed objects (enforcement session, connection health)
  policy.py      Scheduling rules: is the PC allowed on now, and until when (pure functions)
  pc.py          SSH and network checks for the Windows PC
  db.py          SQLite storage (including paired PCs)
  config.py      Settings read from the environment
  branding.py    Labels a hub that isn't the real one (INSTANCE_LABEL)
  version.py     Which commit is running, and logging when it changes
  notify.py      Phone notifications via ntfy
  static/        Web UI (plain JavaScript, no build step): app.js, plus tz.js (dates) and timeline.js
                 (graph and event-log logic); icons/ and manifest.webmanifest for home-screen bookmarks
agent/           The PC Monitor app for Windows (C#, a Windows service), its tests and its test-laptop scripts
demo/            demo-api.js: a pretend server that runs in the browser, for the GitHub Pages demo
tests/           Python tests with a fake PC and clock; Node tests for dates and the graph; a browser
                 check of the demo
scripts/         seed_demo.py fills a throwaway database with made-up history; build_demo.py builds the demo;
                 make_icons.py makes the PNG icons from the SVG logos; agent_client.py is a test client for
                 the agent API (test hub only)
data/            Created on first run: pcmonitor.db (history, settings, accounts), SSH key, secret key, and
                 agent-tls/ (the hub's key for the agent port)
```

The scheduling rules are pure functions, so they're tested without a database or network. Everything else is
built in one place, `create_app()`, and passed in: the monitor is given its config, database, PC client and clock.
That's what lets the tests drive a whole simulated evening with a fake PC and a fake clock.

To back up, copy the `data/` folder. It includes the hub's key (`agent-tls/`): without it, every paired PC has to be paired again.

To update, run `git pull && docker compose up -d --build`. When a new version starts for the first time, the event
log shows **Server updated** with the old and new commit (in the System row, so admins only), and the bottom of
**Settings** shows which version is running. "(modified)" means it was built with changes that weren't committed.
If you downloaded the files as a ZIP instead of using Git, updating still works, but the version shows as unknown
and no update is logged.

**Preview with fake data (no PC needed):**

Linux / macOS:

```bash
DATA_DIR=./demo-data uv run python -m scripts.seed_demo
DATA_DIR=./demo-data DRY_RUN=true CHECK_ARP=false PC_HOST=127.0.0.1 PC_SSH_USER=x \
  ADMIN_PASSWORD=demo12345 uv run python -m app.serve
```

Windows (Command Prompt):

```bat
set DATA_DIR=demo-data
set DRY_RUN=true
set CHECK_ARP=false
set PC_HOST=127.0.0.1
set PC_SSH_USER=x
set ADMIN_PASSWORD=demo12345
uv run python -m scripts.seed_demo
uv run python -m app.serve
```

Windows (PowerShell):

```powershell
$env:DATA_DIR="demo-data"; $env:DRY_RUN="true"; $env:CHECK_ARP="false"
$env:PC_HOST="127.0.0.1"; $env:PC_SSH_USER="x"; $env:ADMIN_PASSWORD="demo12345"
uv run python -m scripts.seed_demo
uv run python -m app.serve
```

Then open http://localhost:8080 and sign in as `admin` / `demo12345`. The agent port is on https://localhost:8443. These variables only last for that terminal window. Run the seed step once only, because running it again adds a second copy of the fake history.

## Development

Dependencies are managed with [uv](https://docs.astral.sh/uv/): they're listed in `pyproject.toml` and pinned in `uv.lock`.

```bash
uv sync                      # install everything, including dev tools
uv run ruff check .          # lint
uv run ruff format .         # format
uv run mypy                  # type check (strict)
uv run pytest                # Python tests
sh tests/run_tz_tests.sh     # date and graph tests in five device time zones (needs Node)
```

**The live demo** is the real front end (`app/static`) with `demo/demo-api.js` loaded first. That script
answers the page's `/api/` requests in the browser with made-up data, so GitHub Pages can host it without a
server. To try it locally:

```bash
python scripts/build_demo.py              # writes _site/
python -m http.server -d _site 8000       # open http://localhost:8000
```

A workflow publishes it to GitHub Pages whenever `main` changes. If you change the API, update `demo-api.js` to
match: CI builds the demo and checks it in a real browser, and a test fails if its event labels drift from the
server's.

GitHub Actions runs all of these on every push and pull request, builds the Docker image and checks it starts,
and checks the demo site works. Dependabot opens a pull request when a dependency or action has an update.
