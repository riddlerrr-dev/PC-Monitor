# 0004: The agent enforces the allowed hours, online and offline

- **Status:** accepted 2026-12-16 (approved with the plan for #17).
- **Issue:** #17. **Builds on:** 0001 ("Enforcement model", "Shows a message", "Shuts the PC down", "Fast Startup"),
  0002 (the plan, commands, events) and 0003 (the data folder, which this changes). **Used by:** #18 (moves the real
  PC off SSH; tamper alerts), #19 (the installer).

## Context

Until #17 the agent kept a copy of the plan but didn't act on it. To replace SSH it has to warn, count down and shut
the PC down itself, also when it can't reach the hub, and the child mustn't be able to get extra time by changing the
clock, cancelling the shutdown or tampering with the agent's files. The rules stay on the hub (0001): the agent only
follows the list of allowed times it was sent, plus a small weekly backup for when the list runs out.

## Decisions

### What "now" is: the trusted time

The PC's clock is never trusted on its own. A standard user can't change it, but an administrator, the BIOS or a flat
clock battery can. The agent's **trusted time** is the hub's `hub_time` from the last check-in, moved on by a counter
that changing the clock doesn't affect. Enforcement, warnings and event times all use it. The agent's own timers
(check-ins, the folder check) use the counter alone, so setting the clock back can't stall them either.

- **The counter** is `GetTickCount64` (`Environment.TickCount64`): milliseconds since Windows started, which Microsoft
  documents as counting through sleep and hibernation. `QueryUnbiasedInterruptTime` was rejected because it stops
  during sleep, so a PC asleep through the end of its allowed time would wake up "earlier" than it is. A full shutdown
  or restart starts the counter again from zero, so it is also the PC's uptime.
- **While the PC is on**, changing the clock changes nothing. A clock more than 5 minutes off the trusted time is
  reported once as `clock_wrong` (and again only after it has been right in between).
- **At start-up and resume, without the hub:** if the PC's clock is more than 2 minutes earlier than the saved trusted
  time (at start-up) or the counted-on one (at resume), the clock was set back or the clock battery is flat. The PC
  then counts as **not allowed** until it reaches the hub, and `clock_wrong` is reported. Otherwise the later of the
  two is used, so a counter that missed some of a sleep never gives extra time.
- **"Set back" is saved** in `time.json`, so restarting doesn't clear it. Only `hub_time` does.
- **Reaching the hub** re-anchors the trusted time on `hub_time` and clears "set back", so a flat battery never locks
  the child out for good. If the PC's clock is more than 5 minutes off `hub_time`, that is reported once per episode
  (not again if the set-back report already covered it).
- **A flat clock battery while online.** At start-up or resume, if the clock being set back is the only reason the PC
  isn't allowed (the trusted time says allowed) and Windows reports a network, the agent waits up to 3 minutes for the
  hub before the countdown. If the hub answers, its time decides. Otherwise the countdown starts. Without this, a PC
  with a flat battery would shut down at every cold start before its first check-in.
- The trusted time is saved atomically about once a minute, when it changes meaning (set back, hub reached), and at
  service stop.
- **The words never blame the child:** "PC clock was 3 hours behind the hub's (set back, or the clock battery may be
  flat)". `clock_wrong` is an **Enforcement** event, so parents see it.

**Known limits.**

- Someone with access to the BIOS can set the clock **forward** while the PC is off and start it offline. That looks
  like time passing and can't be detected until the PC reaches the hub, where it is reported. It can move the PC into
  a later allowed time, or past the end of a dated Block.
- **Fast Startup** is a hibernation. After it, Windows probably works out the elapsed time from the hardware clock, so
  a BIOS clock change during a Fast Startup shutdown is treated like one during a full shutdown: set back, it is
  caught against the counted-on trusted time; set forward, it is the limit above. *What the test laptop showed is
  recorded under "Checked on the test laptop".*
- A PC whose clock was found set back and that the hub has **unpaired** (401, so no `hub_time`) stays not allowed
  until it is paired again or the agent is uninstalled. That is deliberate: the alternative is trusting a clock known
  to be wrong.

### Which allowed times apply

- **Until the plan's horizon:** the plan's windows, exactly as sent (Block and extra time are already in them).
- **After the horizon** (offline for about 4 weeks, or unpaired): the weekly `backup`, in the hub's IANA time zone,
  never the PC's own. Each local date gets the holiday rule (if on, and with no end date or a date not yet passed) or
  that weekday's rule: `window` (an end at or before the start runs past midnight), `all` (midnight to midnight) or
  `none`. Local times become UTC as Python's `zoneinfo` does with `fold=0`: in the repeated hour the earlier instant,
  in the skipped hour the offset from before the change. So the agent and `policy.py` agree on the clock-change days.
- **The join.** Backup times are cut at the horizon and merged with plan windows that touch them, also across
  midnight. A window that runs up to the horizon and carries on in the backup has no warning or shutdown at the
  horizon itself.
- **Block after the horizon:** a dated Block removes the backup's time before its end. An open-ended Block removes
  everything after the horizon until the PC reaches the hub again (decided with Alex).
- A deadline more than 7 days away counts as none (no warnings), as on the hub.
- **Shared cases.** `tests/test_agent_policy_cases.py` writes `fixtures/policy-cases.json` from `policy.evaluate()`
  (whether each time is allowed, why, and the deadline), covering past-midnight windows, both clock changes in
  Europe/London and one in America/New_York, holiday with and without an end date, a dated and an open-ended Block,
  and the join. The agent's tests check every case. The Python test fails if the file is out of date.

**When Windows can't find the time zone.** The plan's windows are in UTC; the zone only matters for the backup. So a
plan is **never refused** for a zone Windows can't find (the issue first said it should be). A refused plan would leave
the agent on an old one, without new Blocks or extra time. The plan check only makes sure the name is there and well
formed. If the zone can't be found (perhaps in Safe Mode), the backup uses a **fixed offset**: the zone's offset at the
horizon, saved in `time.json` whenever the zone could be found, or UTC if it never was. A warning is logged once. The
error is at most the daylight-saving hour, and only after the horizon. It is never "always allowed".

**No saved plan** (not paired, or paired but no plan yet): nothing is enforced, and that is logged once. The installer
(#19) pairs before the child's account becomes a standard one. **`enforcement_enabled: false`**: monitor only, and any
shutdown the agent scheduled is cancelled. Offline, the last saved value stays in force.

### Warnings and shutdown

A port of `monitor.py` (`_allowed`, `_not_allowed`) and `EnforcementSession`, with the same wordings, run every 2
seconds, except that **the agent does the timing itself** (below):

- Warnings at the minutes in `warnings` before the deadline, each once per deadline, with the time in the hub's zone.
- **The deadline moves** (extra time, unblocked, a new plan): the shutdown is called off, and warnings start again for
  the new deadline. A countdown is always called off once the PC is allowed, including when the new deadline is more
  than a week away. (The test laptop found that case: a countdown and "no end within a week" both had no deadline,
  compared equal, and the PC shut down after an Unblock.)
- **A countdown called off doesn't count.** The hub counts its countdown as an attempt, and gives a Block's countdown
  once per session, because its countdown is a Windows shutdown timer. The agent's countdown sends nothing until it
  ends, so one called off (Unblock, extra time) isn't an attempt: Block again and the countdown is given again. (The
  test laptop found this: the second Block shut the PC down at once, "attempt 2".)
- **A new session** starts at service start and at every resume (sleep and Fast Startup). It reports `power_on` or
  `power_on_outside`. Outside allowed time, blocked, or with the clock set back, the `grace_seconds` countdown is
  shown, then the shutdown.
- **Modern Standby: waking is the screen coming on.** The test laptop uses Modern Standby (`powercfg /a`: "Standby (S0
  Low Power Idle) Network Connected"), as many new laptops do. There, Windows' resume signal to services is
  unreliable: it came about 6 seconds after the laptop *went into* standby, sometimes more than once, and once not at
  all. So on a PC with Modern Standby (`GetPwrCapabilities`, `AoAc`), the agent also listens for the screen turning on
  and off (`PowerSettingRegisterNotification` for `GUID_CONSOLE_DISPLAY_STATE`, with a callback, so the service needs
  no window). A resume signal while the screen is off is ignored; a resume and the screen coming on within 10 seconds
  are one wake. Other PCs use the resume signal alone, as before. Waking outside the allowed hours is then a new
  session, as after Fast Startup: "PC turned on or woke from sleep" and the countdown. Listening can fail; the agent
  then logs a warning and relies on the resume signal.
  - **The screen coming on is a wake only if it was off for 30 seconds or more and Windows went into standby
    meanwhile**: Kernel-Power event 506, "The system is entering Modern Standby", read from the System log (only that
    event; nothing about what is done on the PC). On the test laptop, Start → Shut down dips into standby for 3
    seconds and comes back, twice or more (also with the agent stopped: it is the laptop, and a shutdown from a command
    is unaffected), and each blink of the screen was reported as "PC turned on or woke from sleep". The screen also
    goes off on its own when the PC is idle, without standby. Every real sleep on the laptop had event 506 ("Screen
    Off Request") within a second of the screen going off; the shutdown dips had it too, which is why the 30 seconds
    are needed as well. A real sleep under 30 seconds loses only its power-on event: a countdown someone saw carries
    on, and the box shows again to whoever is at the screen. On the test laptop the screen going off when idle is
    itself Modern Standby (event 506, reason "Idle Timeout", even with sleep set to never), so the screen coming back
    after an idle spell of 30 seconds or more is a wake, with its "woke from sleep" event. That is kept: a child who
    leaves the PC until it sleeps and comes back after the end must get the countdown. A screen off without standby
    (a PC that stays awake) is not a wake.
  - The entry may reach the log a moment after the screen comes on, so the log is looked at again for up to 10
    seconds, and nothing is enforced meanwhile: otherwise the deadline from before the sleep could be acted on (a
    shutdown with no notice) before the wake starts afresh with the countdown. If the log can't be read, the agent
    logs a warning and the 30 seconds alone decide.
- **Nothing is shown while the screen is off.** In standby the agent keeps running now and then, and boxes it showed
  were still up, out of date, on waking (with Windows not closing them at their timeout while asleep). So with the
  screen off, nobody counts as at the screen: warnings are still counted and reported, a hub message is acknowledged
  as not shown, and the box that is due shows when the screen comes on. The 30-second put-back is only for someone at
  the screen.
- **A wake during the countdown carries on with it.** Each false resume used to start the countdown again and report
  another power-on, so sleeping during it bought another minute. Now a wake while counting down (or after the shutdown
  was sent) reports nothing and keeps the countdown's end, and whoever is at the screen counts as just arrived: the box
  shows the time left, with at least 30 seconds, once (below). If the countdown ran out while the PC was asleep, the
  shutdown is sent on waking with no box: on the test laptop, woken 3 seconds before the end of the countdown, it shut
  down with no notice. That is a known limit: the child saw the countdown before putting the PC to sleep.
  This holds only for a countdown someone saw. One shown to nobody (it started at the sign-in screen, or a Block
  arrived while the screen was off) doesn't hold back a wake: waking is reported as a power-on and gets the full
  countdown, as a Block that arrived while the PC was off would. A wake is also taken again straight after each
  check-in, before its plan is acted on: offline in standby, the check-in that brings a Block can be under way as the
  screen comes on.
- **A service restart isn't a power-on.** After an upgrade or a crash recovery the service starts in the middle of a
  session. If Windows has been up for 5 minutes or more, the agent logs "restarted" and reports no power-on event.
  Enforcement is as normal.
- **The shutdown** is `InitiateShutdownW`: a full shutdown with power off, forcing other sessions and apps, a planned
  reason, never Fast Startup. If the PC is still on 30 seconds after it was sent, it is sent again and the attempts
  are counted. (The hub waits 45 or 90 seconds because it works over SSH; the agent is local.) "Already shutting down"
  counts as success. Failures are retried at most every 10 seconds and reported as `shutdown_failed` on the first and
  every 10th.
- **Messages** go to the session at the screen (`SessionPicker`, `WTSSendMessageW` without waiting). Each box has a
  timeout so old ones don't pile up: a warning closes when the next is due (or at the deadline), a countdown at the
  shutdown, a hub message after 30 minutes. A box can't be closed early, so a warning stays up after extra time
  until its own timeout.
- It applies to the whole PC, whoever is signed in, a parent included. With nobody signed in, nothing is shown and the
  shutdown still happens.
- **Signing in or unlocking during a countdown or the warnings** shows the box again, with the time left, as it was
  shown to nobody (the sign-in screen) or to a locked screen. The agent asks every pass who is at the screen, signed in
  and unlocked (`WTSSessionInfoEx`; polling, not session-change notifications, keeps it in the one loop and testable).
  With under 30 seconds left, the shutdown is put back to give them 30 seconds to save, once per shutdown, so locking
  and unlocking can't keep putting it off; at most 30 seconds are gained (40 if the box waits for the hub, below). (Asked for by Alex after the test laptop
  showed a child signing in during the countdown had no warning at all. The hub over SSH has the same gap.) The same
  30 seconds are given when a first warning comes with less than that left: in Modern Standby the agent only runs now
  and then (on the test laptop the 1-minute warning came with 8 seconds left), or a parent set the end seconds away.
  A box sent while the screen is locked shows on the lock screen (Windows does that), so after unlocking the child may
  see it twice, the second time with the time left brought up to date.
- **The hub is asked before a box that may be out of date.** A box can't be taken back (below), so the child shouldn't
  be shown a countdown the hub has already called off. On the test laptop, switched on after an Unblock, the saved
  plan still said blocked: the child signed in to the countdown, then got "Shutdown cancelled" seconds later, with the
  first box still up. Asked for by Alex, so that children aren't arguing with a box that was already wrong:
  - **At switch-on and waking**, the agent checks in before acting on the saved plan, trying every 2 seconds for up
    to 10 seconds; then it goes by the saved plan as before. The power-on event waits too, so it says what the hub
    said.
  - **At signing in or unlocking** during a countdown or the warnings, the box waits for a check-in, for up to 10
    seconds, unless the hub answered in the last 2 seconds.
  - Neither waits when the hub is known to be offline: it hasn't answered for a minute while the PC was awake (failed
    check-ins in Modern Standby, which often has no network, don't count). Retries while waiting don't grow the
    offline back-off.
  - The 30 seconds for someone who arrives with less left are claimed as they arrive, so the shutdown can't come while
    their box waits, and only that arrival gets the wait added: at most 40 seconds, once per shutdown. Locking and
    unlocking again gets the box with the time left, and nothing more (tested).
  - "Shutdown cancelled" is shown only if the countdown or a warning was shown to someone: otherwise it isn't news.
  - A check-in to a hub that accepts the connection but doesn't answer can take up to its 20-second limit, so a wait
    can last that long in that case.
  - Two boxes can still happen: when the hub can't be reached in time, or when a parent presses Unblock while a box is
    up. The cancelled box then goes on top, as below.
- **Check-ins every 5 seconds when a shutdown is near:** during a countdown, and in the last minute before a deadline
  the child was warned of, failed ones included (offline, that is about a dozen tries, then the usual growing waits).
  An Unblock or extra time then reaches the agent within about 5 seconds. At one check-in every 30 seconds, an Unblock
  25 seconds before the end of a countdown arrived after the shutdown on the test laptop; over SSH the hub acted at
  once. The first build of this failed too: uvicorn closes an idle connection after 5 seconds, so a check-in 5 seconds
  after the last one reused a connection just as the hub closed it ("ResponseEnded"), and one failure put the agent
  back on its slower retries. So a connection idle for 2 seconds is never reused, and failures are retried at once.
- **"Shutdown cancelled".** When an Unblock or extra time gives the child longer, a box says so with the new end time
  ("Shutdown cancelled. This PC can stay on until 21:30."). If a warning for the new end is due at once, it is one box
  ("… can now stay on until 21:30, 11 minutes from now …"), not two. Less time (the end brought forward) just gets its
  warnings. The old countdown or warning box **can't be closed early**: `WTSSendMessageW` has no way to close a box it
  showed, and each closes only at its own timeout. So the new box goes on top and stays up at least as long as the old
  one can (and at least 30 seconds). Closing boxes would need a program in the child's session, such as the tray app.

**The agent does the timing; Windows' shutdown is never scheduled ahead** (decided with Alex at the laptop tests).
The first build did as the hub does: each warning scheduled Windows' shutdown for the deadline, and the countdown
gave Windows a 60-second grace period. On the laptop, Windows then showed its own "You're about to be signed out"
notices on top of the agent's boxes, at times of its choosing, so the child got two notices that didn't match. Now
warnings and the countdown are only the agent's boxes, and the shutdown is sent with no delay when the deadline or
the countdown's end is reached. That also leaves nothing for `shutdown /a` to cancel (on the first build `Child`
cancelled it, and the agent's retry shut the PC down 31 seconds after the planned time).

Options considered: keeping both (two notices); scheduling Windows' shutdown as a fallback a minute after the deadline
(Windows' notice still shows in that last minute). What's lost is the fallback if the agent isn't running at the
deadline. A standard user can't stop or change the service (0003), Windows restarts it if it crashes, and the
watchdog below covers a loop that is stuck without crashing.

### The loop watchdog

Everything the agent enforces happens in its one main loop. Every call it makes has a time limit, but a loop stuck
for some unexpected reason (a deadlock, say) would mean no enforcement at all, now that Windows has no shutdown of its
own scheduled. So a watchdog thread checks every 15 seconds that the loop is coming round. Before each pass and before
each wait the loop says by when it will be back. If it is more than **2 minutes** late, the watchdog logs it (event log
and local log) and ends the process with `Environment.FailFast`. Windows counts that as a failure, so the service's
recovery actions restart it 5 seconds later (0003).

- The watchdog's clock is `QueryUnbiasedInterruptTime`, which doesn't count sleep or hibernation. With
  `GetTickCount64` every wake from sleep would look like a stall.
- A long wait the loop asked for (the 3-minute lockdown retry) isn't a stall.
- So that a slow hub can't hold a pass near the limit, a pass starts no new call to the hub after 60 seconds: further
  event batches and acknowledgements wait for the next pass. Each call is limited to 20 seconds.
- A restart after a stall is logged as "restarted" (Windows has been up for more than 5 minutes), not a power-on.

### Messages from the hub

Each unexpired `message` command is shown once, then acknowledged: `shown`, or `not_shown` if nobody is at the screen.
The id and answer are saved in `shown.json` **before** the acknowledgement and kept until the command expires, so a
lost acknowledgement gets the same answer again and the message never shows twice, also across a restart. Expired
commands are ignored; unknown types are ignored and logged once per type.

### Events

Each event gets an id and its trusted time when it happens and is saved at once in `events.json` (atomically), so it
survives a shutdown. After each successful check-in they go to the hub in batches of at most 100, and each is removed
when the hub answers `stored`, `duplicate` or `rejected`. A failed send keeps them. The queue holds at most 1,000;
when full, the oldest are dropped and that is logged once. Messages are cut to 200 characters.

### The agent's files: the owner rule

Every file the agent reads from its folder (pairing, plans, `time.json`, `events.json`, `shown.json`, a pairing
request) is opened **without following links**, and checked on that handle: it must be a regular file (not a link or a
folder) with **exactly one name**, **owned by SYSTEM or Administrators**. Otherwise it is ignored and logged, and the
previous good copy is used where there is one (plans). A standard user can't make a file owned by either. The one-name
rule stops a hard link to some other administrator-owned file that the user can write to.

Every file the agent writes is created with the locked permissions set explicitly (SYSTEM and Administrators only,
protected), not inherited from the folder, and under a new unique temporary name. So a file written while the folder's
permissions were loosened can't be changed by anyone else.

**Why the folder can be loosened at all.** A child who creates `C:\ProgramData\PCMonitor` before the install and keeps
a handle open to it with `WRITE_DAC` can loosen its permissions after the agent has locked it. The handle was granted
before the lockdown, and Windows doesn't check it again. It also lets them write files (owned by them) and delete the
agent's files. So:

- **At start-up** an untrusted folder is locked, and only entries that pass the owner rule are kept (0003, step 4).
- **Every 30 seconds** (on its own timer, as check-ins back off to 4 minutes offline) the lockdown is checked on a
  handle and set back if needed, and every state file that is missing or breaks the owner rule is written back from
  memory, with a warning. If the folder was replaced by a link or removed, the full lockdown runs again.
- **Before a pairing request is used**, the lockdown is checked again, and the request must pass the owner rule.
  Otherwise it is deleted unread, nothing is done, and a warning is logged. `pair.ps1` makes Administrators the
  request's owner, so this doesn't depend on Windows' default owner for an administrator's files.
- **The trick needs a handle opened before the install and kept open.** Any restart closes it. So the installer (#19)
  should finish with a restart. It needs one anyway: the child's switch to a standard account only takes effect when
  they sign in again.

Tamper alerts for all of this are #18; for now it is logged.

### The log

"Plan saved" is no longer logged at every check-in: at one every 30 seconds it filled the local log (5 files of 1 MB)
in about 10 days. The first plan is logged, and after that "The plan changed: …" only when the allowed times (in the
stretch both plans cover), the warnings, the countdown, enforcement or the backup change, not `hub_time`, the horizon
or commands.

## Consequences

- The agent can shut the test laptop down at any time its plan doesn't allow, so the test hub runs with `DRY_RUN=true`
  while the agent is tested (docs/testing.md); turning enforcement off instead would reach the agent too.
- Until #18 both the hub (over SSH) and the agent report power-on and warning events, so some appear twice on the test
  hub.
- A PC whose clock battery is flat and has no network shuts down at every start until it reaches the hub. That is the
  price of not trusting a clock that could have been set back; the hub then reports it, so a parent can fix the battery.

## Checked on the test laptop

Windows 11 Pro 22H2 (`pc-monitor-test-pro`), 2026-12-16:

- **The message timeout works without waiting.** With `bWait` false, the 15-minute warning box closed by itself when
  the 5-minute one was due, without anyone clicking OK.
- **`shutdown /a` as `Child`** cancelled the first build's 60-second Windows shutdown (event 1075, "aborted by
  Child"); the agent sent it again 31 seconds after the planned time and the PC went off. With the agent doing the
  timing there is nothing pending to cancel: on that build, `shutdown /a` as `Child` during a Block countdown said no
  shutdown was in progress, and the PC went off on time, 60 seconds after the Block.
- **Unblock during a countdown** didn't cancel it on the first build (the bug above); fixed and checked again: the
  log says "Cancelled the pending shutdown: now allowed", and the PC stays on.
- **Windows' own notices** ("You're about to be signed out") showed on top of the agent's warnings, which led to the
  agent doing the timing. On that build, Block and then Unblock showed only the agent's countdown, and Windows logged
  no shutdown request (no event 1074).
- **Block again after an Unblock** shut the PC down at once on that build (the countdown called off still counted);
  fixed so it gets its countdown again; checked on the next build (the second Block got its 60 seconds).
- **Offline, Wi-Fi off:** the 15, 5 and 1 minute warnings and the shutdown at the end of the allowed time; then
  switched on outside the hours from a full shutdown and from a Fast Startup shutdown: the countdown, then shutdown.
  At switch-on the countdown was shown to nobody (the sign-in screen), which led to showing it again on sign-in.
  From sleep, the same; but the resume signals described above restarted the countdown (fixed). Back online, the
  waiting events all went to the hub (the queue was empty) and the countdown under way was cancelled. The test hub
  showed each at the time it happened, marked "reported late" if it arrived more than 5 minutes after (the last two,
  2½ minutes late, weren't, as designed).
- **Fast Startup never happened on this laptop.** It is switched on (`HiberbootEnabled` 1), but every boot in the event
  log is a full start (Kernel-Boot event 27, "boot type 0x0"), probably because of the boot menu for its two Windows
  installs. "Shut down" from the sign-in screen went into Modern Standby first, then shut down fully. So the Fast
  Startup checks show a full shutdown here, and resuming from a Fast Startup image is still unchecked.

- **Unlock and extra time during the warnings:** locked during the 5-minute warning (the box also showed on the lock
  screen) and unlocked a minute later: "This PC will shut down in 4 minutes (at 23:53)". Extra time 47 seconds before
  the end reached the agent 13 seconds after the 1-minute warning: "Shutdown cancelled. This PC can stay on until
  00:00", and no shutdown. Unblock with 8 seconds left on the countdown: cancelled, with the box. In an earlier try the
  laptop went into Modern Standby during the warnings: the agent kept running, only now and then, so the 5-minute and
  1-minute warnings came 41 and 52 seconds late, and the shutdown on time, during standby.
- **Modern Standby, waking after the end** (the build that watches the screen): in standby from 00:02:14 with the
  end at 00:08; the agent ran now and then with no network. The screen came on at 00:07:57: one "PC turned on or woke
  from sleep outside allowed hours" event, the countdown, and the shutdown 61 seconds later. A "30 seconds" warning
  shown during standby was still up on waking, which led to showing nothing while the screen is off.
- **Modern Standby, with nothing shown while the screen is off:** in standby from 00:24:06 with the end at 00:30. The
  1-minute warning at 00:28:49 was counted but not shown, and the agent shut the PC down during standby at 00:29:04.
  Switched on at 00:30:05: a power-on outside the hours and the countdown; signed in at 00:30:11 to a box saying 53
  seconds; shut down at 00:31:05.
- **A Block while asleep:** asleep from 00:32:42, the Block arrived at 00:32:50 and its countdown was shown to nobody.
  The screen came on at 00:33:08: the countdown carried on (one box, 43 seconds), and an Unblock at 00:33:24 called it
  off, but no power-on was reported for the wake. That led to the rule that only a countdown someone saw holds back a
  wake. On the next build, the laptop had no network in standby, so the Block came with the check-in under way as the
  screen came on (01:18:22): the countdown started first, then the wake carried on with it, with no power-on and two
  boxes (60 and 61 seconds). That led to taking a wake again after the check-in.
- **A countdown seen, then sleep:** blocked at 01:21:32 with the box shown, asleep at 01:22:12, woken at 01:22:29 with
  3 seconds left: no power-on, the shutdown put back to 30 seconds with the box, and the shutdown at 01:23:00.
- **A Block while asleep, after the fix:** asleep, Block, woken at 01:33:15: one "PC turned on or woke from sleep while
  blocked" event, one 60-second box, and the shutdown at 01:34:16.
- **The clock set back from `Admin`, online:** `Set-Date` 3 hours back for 45 seconds, then put right. Enforcement went
  on by the trusted time, and the test hub got one "PC clock was wrong" event: "PC clock was changed while the PC was
  on: it is now 3 hours behind PC Monitor's time, which it keeps using". (A test hub on an image from before this
  change refused the event, and the agent dropped it, as designed for a rejected event.)
- **Switched on after an Unblock while off** (the build that asks the hub first): blocked and shut down at 02:10:43,
  then unblocked. Started at 02:12:05 with the saved plan still blocked; reached the hub 4 seconds later, inside the
  10-second wait: "PC turned on", and no box at all on signing in.
- **The BIOS clock set back a day, offline:** reported at start ("PC clock was 24 hours behind the last time PC Monitor
  saved the time …"), then the countdown ("This PC's clock looks wrong …") after the 10-second wait for the hub, and
  the shutdown. Started again still offline: the countdown at the sign-in screen; Wi-Fi on, the hub was reached 5
  seconds later, "its time is trusted again", and the shutdown was called off with no box, as nobody had seen the
  countdown. The events reached the hub marked "reported late", with the trusted time carried on from the last save
  (the agent can't know how long the PC was off).
- **The BIOS clock set back a day, online** (as a flat clock battery would look): reported at start, the hub reached 4
  seconds later, its time trusted again, "PC turned on" and no countdown. Windows had no network yet at the start, so
  the 3-minute wait for the hub's time didn't begin; the 10-second wait covered it.
- **The counter** (`GetTickCount64`): across a sleep of 86 seconds it went up 487.8 seconds over 488 on the clock,
  so it counts through Modern Standby; after a full shutdown it started again from zero.
- **Start → Shut down doesn't shut this laptop down:** it dips into Modern Standby ("Sleep, Hibernate, or Shutdown")
  and is woken 3 seconds later ("SetThreadExecutionState"), sometimes twice, then shuts down after 44 seconds or, as
  often, not at all. The same with the agent stopped, and in the event log back to 15 December, before the screen
  was watched. Restarts, `shutdown /s` and the agent's own shutdowns are unaffected.
- **Telling sleep from a blink of the screen** (the build that reads the standby log): a sleep of 86 seconds, "Windows
  was in standby: woke" at the first look, and one "woke from sleep" event; Start → Shut down, "12 seconds off: too
  short to be a sleep", and no event; the screen off after a minute idle (sleep set to never) went into standby
  ("Idle Timeout"), so moving the touchpad 69 seconds later was a wake.
- **Plain Safe Mode, blocked:** "started (in Safe Mode)", the saved plan loaded, "Can't listen for network changes"
  once and no repeated starts. With no network, the countdown came after the 10-second wait for the hub, at the
  sign-in screen; signing in got the box 10 seconds later (the box waits for the hub until it has failed for a minute),
  with 43 seconds left; the shutdown on time. The next start, normal Windows after an Unblock, reached the hub in 4
  seconds: "PC turned on" and no countdown.
- **A message while nobody is signed in:** acknowledged at once as not shown ("nobody is signed in at the screen"),
  and not shown on signing in afterwards.

*Still to check:* resuming from a real Fast Startup image, and a BIOS set-back across one (a PC with one Windows: every
start of the test laptop is a full one); and Windows Home.
