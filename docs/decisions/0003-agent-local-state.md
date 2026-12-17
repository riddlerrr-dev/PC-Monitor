# 0003: The agent's data folder, pairing on the PC, and staying on

- **Status:** accepted 2026-12-16 (approved with the plan for #16).
- **Issue:** #16. **Builds on:** 0001 ("Runs as a service", "Data folder", "Fast Startup") and 0002 (pairing,
  pinning). **Used by:** #17 (enforces from the saved plan), #18, #19 (the installer reuses the pairing request).
- **Changed by 0004 (#17):** step 4 of the lockdown keeps files that pass the owner rule; every file read must pass
  it; the lockdown is checked again every 30 seconds and before a pairing request is used. Marked below.

## Context

The agent runs as SYSTEM on a PC used by a child who may try to switch it off or trick it. It keeps a token that
lets it talk to the hub, the hub's pin, and the latest plan, which #17 enforces when the hub can't be reached. Those
must survive power cuts, must not be readable or changeable by a standard user, and must never come from someone
other than the agent or an administrator. Something has to tell the agent to pair before the installer (#19) exists,
without giving a standard user a way to do it.

## Decisions

### The data folder, `C:\ProgramData\PCMonitor`

| File | What it holds |
|---|---|
| `pairing.json` | Hub host and port, pin, agent id and token. One file, so a new pairing replaces it in one step |
| `plan.json` | The latest plan, exactly as received (including `hub_time`) |
| `plan.previous.json` | The plan before it, used if `plan.json` can't be read |
| `pair-request.json` | An administrator's request (below), deleted as soon as the agent reads it |
| `pair-result.json` | The agent's answer to a request; never holds the token or the code |
| `time.json` | The trusted time, whether the clock was found set back, and the hub's time zone offset (#17, 0004) |
| `events.json` | Events waiting for the hub (#17, 0004) |
| `shown.json` | Hub messages already shown or found nobody to show to, until they expire (#17, 0004) |
| `logs\agent.log` | The local log: 1 MB per file, 5 files kept |

**Locking it down, at every start, before anything in it is read:**

1. Open the folder **without following links** (`FILE_FLAG_OPEN_REPARSE_POINT`) and check, **on that handle**, that
   it is a real folder. A junction or symlink (which a standard user can make in ProgramData), or a file, is deleted
   (the link itself) and a folder created, already locked. It is then opened and checked again on a new handle,
   because the link could have been put back in between. If it is still not a real folder, this attempt fails.
   Security is only ever set through a handle that passed the check, so it can't land on whatever a link points
   to. The handle doesn't share delete access, so the folder can't be renamed or swapped while it is held.
2. **It is trusted only if** it is already owned by Administrators with a protected DACL giving SYSTEM and
   Administrators full control and nobody else anything (`O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)`).
3. The owner and DACL are set anyway, using the backup, restore and take-ownership privileges, then read back.
4. **If it wasn't trusted, everything in it that breaks the owner rule is deleted** (changed by 0004): only real
   files with one name, owned by SYSTEM or Administrators, are kept, and they get the locked permissions. So are
   the `logs` folder, if owned by one of those, and the files in it that pass the same rule. A standard user can't
   make a file owned by either, so anything they planted goes: a planted `pairing.json` would point the agent at
   the child's own "hub", and a planted plan or request would be acted on. (#16 deleted everything. That also
   threw away the agent's own pairing whenever the folder had merely been loosened.) The walk never follows links.
   Links are deleted as links, and files are deleted by name only, so a hard link's other names, such as a system
   file, are untouched.
5. **While running** (0004), the lockdown is checked again on a handle every 30 seconds and before a pairing
   request is used. A loosened folder is locked again without deleting anything, and any of the agent's files
   that is missing or breaks the owner rule is written back from memory.

**A failed lockdown never stops the service.** Exiting would only start a crash loop: Windows keeps repeating the last
restart action, so the service would start and stop every 5 seconds without ever doing anything (the test laptop
showed this in Safe Mode, below). Instead it keeps running without reading or writing the folder (so no pairing,
saving or check-ins), writes an event-log error (again at most once an hour), and tries again every 3 minutes.

Known limit: a process that opened the folder before it was locked can keep a handle that blocks the lockdown. The
agent then keeps retrying and logging, which #18's tamper alerts can report.

### Saving

Every write goes to a temporary file in the same folder, is flushed to disk, then moved over the old file with
`MoveFileEx(REPLACE_EXISTING | WRITE_THROUGH)`. A power cut leaves the old file or the new one, never half of one.

A plan is saved only after it passes the check: valid JSON with every field of 0002, every time in UTC with `Z`,
windows in order, not overlapping and within the horizon, and the horizon after the hub's time. Unknown fields are
ignored. The horizon is compared with the plan's own `hub_time`, not the PC's clock, so a PC with a wrong clock
still saves plans; #17 checks the clock. A plan that fails is logged once and the saved one kept.

Before a new plan is saved, the current one, if it was good, becomes `plan.previous.json`. At start-up the agent
reads `plan.json`, or failing that the previous copy, and logs which. A broken `plan.json` is never moved into the
backup slot.

### Pairing on the PC: a request in the locked folder

An administrator runs `pair.ps1`, which checks the folder is locked down, then writes `pair-request.json`
(`{id, action, host, port, code}`) to a temporary file, makes Administrators its owner, and moves it into place.
The agent looks every 2 seconds. It uses a request only if the folder is still locked and the file passes the owner
rule (0004); otherwise it deletes it unread. It
reads and deletes the request at once, so the code doesn't stay on disk, then acts and writes `pair-result.json`.
Only administrators and SYSTEM can write to the folder, so a standard user has no way to start pairing. The
installer (#19) writes the same request.

- `pair`: pairs with the code. The key on the connection that carried the code becomes the pin: the pairing
  connection is a new handler allowed one TLS handshake only, so the reply can't have come over any other
  connection. The old pairing and plan are kept until the new pairing has succeeded, and the old plan until the new
  hub sends one.
- `address`: changes only where the hub is, without pairing again, because the pin, not the address, identifies
  the hub. The new address is saved only if the hub there shows the pinned key (an answer of 401 still proves that).

Results are fixed texts written by the agent, never the hub's replies. A 409 says "Unpair the old PC in Settings
first".

### Talking to the hub

- About every 30 seconds (±10%). When the hub can't be reached, it waits 15, 30, 60, 120, then at most 240 seconds
  (±20%), and goes back to 30 seconds after a check-in works. After 15 minutes it goes in the event log once.
- A resume (`SERVICE_CONTROL_POWEREVENT`, which also covers Fast Startup) checks in at once. A network change checks
  in 3 seconds later and restarts the growing wait.
- In Safe Mode without networking, Windows has no network to listen to, and subscribing to network changes fails
  ("dead network"). The agent then carries on without those events and tries again every 5 minutes. On the test
  laptop the first build let that error stop the service, which crash-looped every 5 seconds for the whole Safe Mode
  session. Nothing that runs at start-up may throw: anything that fails is logged and retried.
- Logging never throws either. Leaving Safe Mode, the event log service stopped before the agent, and the write of
  "agent stopping" threw ("The interface is unknown"). At start-up or in the main loop's error handler that would
  have stopped the service. Failed writes to the event log and the local log are dropped.
- On 401 (unpaired) it keeps all its data, logs once and tries again every 5 minutes. Only a new pairing replaces it.
- TLS 1.2 or 1.3, the pin only (the certificate's dates, name and issuer are ignored), no proxy, no redirects, and
  limits on connecting (10 s), the whole call (20 s) and the reply (256 KiB).

### Who may control the service

`install-agent.ps1` sets the service's DACL and checks it with `sc sdshow`:

```
D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCRC;;;AU)
```

SYSTEM and Administrators keep Windows' default rights. Every other signed-in user may only query the service's
configuration and status and read its permissions: not start, stop, pause, reconfigure or delete it.

### Logs

Important events go to the Windows event log: started, folder locked or emptied, paired, address changed, unpaired
(401), unreachable for 15 minutes, a bad plan, lockdown failures. The local log has more detail. Neither ever holds
the token, the code or a reply from the hub.

## Consequences

- **The SSH message fallback for Windows Home stops working once the agent is installed.** `app/pc.py` writes
  `message.txt` and `show-message.ps1` into this folder and runs them as the signed-in user. A locked folder refuses
  that user, and an untrusted folder is emptied. The test laptop is Pro (it uses `msg`), so #16 isn't affected, but
  the real PC must move from SSH to the agent in one go (#18).
- The agent never trusts a folder it didn't lock. Reinstalling over an old folder keeps only the files the old agent
  (or an administrator) wrote; anything else is deleted.
- The service can be running but unable to work (lockdown failing). That is visible in the event log, and to the hub
  as missed check-ins.
