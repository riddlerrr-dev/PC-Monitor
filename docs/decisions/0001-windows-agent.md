# 0001: Runtime and design for the Windows agent

- **Status:** accepted 2026-12-15, and confirmed by the hello-world's measurements and laptop tests below.
- **Issue:** #14. **Builds on this:** #15 (hub API and pairing), #16 (service), #17 (enforcement), #19 (installer).

## Context

Milestone M1 replaces SSH with a Windows service (the "agent") on the child's PC. The agent enforces the allowed
hours with or without the network, shows messages and warnings to whoever is signed in, and must be hard for a
standard user to stop. It is a different kind of program from the hub: it calls Windows directly, runs as a service,
and antivirus software will look at it. The hub's stack (Python, FastAPI, Docker) is therefore not automatically the
right choice.

## Options

| Need | C#/.NET 10 (LTS) | Go | Python (PyInstaller + pywin32) |
|---|---|---|---|
| Windows service | First-party `Microsoft.Extensions.Hosting.WindowsServices` | `golang.org/x/sys/windows/svc`, mature (Tailscale's Windows service uses it) | pywin32 `servicemanager`; frozen services are fiddly and poorly documented |
| Win32 calls (WTS, CreateProcessAsUser, InitiateShutdown) | P/Invoke via the `LibraryImport` source generator, which works with Native AOT | `x/sys/windows` covers most; the rest via `LazyDLL` | pywin32 covers them |
| Tray app and countdown window later | WinForms and WPF don't work trimmed or under AOT. Either raw Win32 (`Shell_NotifyIcon`, `TaskDialog`) under AOT, or a larger untrimmed build | Raw Win32 or a small systray library | tkinter or pystray, in a large bundle |
| Size and memory | Measured below | Small static binary, low memory (not measured) | Large bundle that unpacks on start; most memory of the three (not measured) |
| Antivirus before code signing | Native AOT gives an ordinary native exe. Unsigned, SmartScreen still doesn't know it | Unsigned Go binaries are often flagged by heuristics, because Go is popular for malware | PyInstaller's bootloader is the most often flagged of the three |
| TLS with a pinned hub certificate | `SocketsHttpHandler.SslOptions.RemoteCertificateValidationCallback` | `tls.Config.VerifyConnection` | `ssl` with `getpeercert(binary_form=True)` |
| Built in CI | `setup-dotnet` on `windows-latest`; Native AOT has to be built on Windows | Can cross-compile from Linux | PyInstaller on Windows |
| Shares code with the hub | No | No | Yes: could import `app/policy.py` |

Python's one real advantage is reusing `policy.py`. The design below keeps the rules out of the agent anyway (only
the small weekly backup in #17), and that backup is checked against `policy.py` with shared test cases, so the
advantage is small. Its packaging, service and antivirus problems cost more.

## Decision

**C#/.NET 10 (LTS, supported until November 2028), published as Native AOT.** Fallback: self-contained, single
file, trimmed.

- The SDK is pinned in `agent/global.json`; packages are locked (`packages.lock.json`) and CI restores in locked mode.
- `IsAotCompatible` turns on the trimming and AOT analyzers for every build, and warnings are errors, so code that
  would break under AOT fails the build.
- Only nuget.org is used (`agent/nuget.config`). The first packages are `Microsoft.Extensions.Hosting` and
  `Microsoft.Extensions.Hosting.WindowsServices`.

### Publish modes, measured with the hello-world

Sizes are from CI (runs 49443235577 and 49443683704, .NET SDK 10.0.405; debug symbols excluded). The AOT and trimmed builds gave no
trim or AOT warnings. Memory is the installed service on the test laptop
after 5 minutes idle (`Get-Process` working set and private bytes).

| Mode | Files | Size on disk | Working set | Private bytes |
|---|---:|---:|---:|---:|
| Framework-dependent (baseline only: needs a .NET runtime, which we won't install) | 35 | 2.3 MB | n/a | n/a |
| Self-contained | 222 | 79.0 MB | 31.6 MB | 9.5 MB |
| Self-contained, single file | 1 | 72.4 MB | 32.7 MB | 9.9 MB |
| Single file, trimmed | 1 | 13.3 MB | 26.3 MB | 8.3 MB |
| **Native AOT** | 1 | **3.3 MB** | **10.9 MB** | **4.9 MB** |

**Native AOT is confirmed.** It is the smallest build by far: a quarter of the trimmed build's size, and under half its
memory. It gave no build warnings, and Defender didn't react to it.

## How the agent meets each requirement

### Runs as a service

Installed under `C:\Program Files\PC Monitor\Agent\`, which only administrators can change, and registered with:

```powershell
New-Service -Name PCMonitorAgent -BinaryPathName '"C:\Program Files\PC Monitor\Agent\PCMonitor.Agent.exe"' -StartupType Automatic
sc.exe failure PCMonitorAgent reset= 86400 actions= restart/5000/restart/5000/restart/5000
sc.exe failureflag PCMonitorAgent 1
```

- It runs as **LocalSystem** (the default) and starts **automatically**, not delayed, so it starts as early as
  possible.
- **The quote marks are part of the stored path.** Without them it would be an unquoted service path, and Windows
  could run `C:\Program.exe` or `C:\Program Files\PC.exe` instead. The installer checks this with
  `sc.exe qc PCMonitorAgent`: `BINARY_PATH_NAME` must start with `"`.
- **Restart on failure:** it restarts 5 seconds after a crash. `failureflag 1` makes a non-zero exit count as a
  failure too. After the third failure Windows keeps repeating the last action, so a service that fails at every
  start restarts every 5 seconds for ever (seen on the test laptop in #16). A clean stop never triggers a restart, which is why #16 locks down who may stop the service.
- The exe refuses to run unless it was started by Windows as a service, so it can't be started by accident, for
  example by double-clicking it.

### Starts in Safe Mode

Windows starts a service in Safe Mode only if a key with its name, whose default value is `Service`, exists under:

- `HKLM\SYSTEM\CurrentControlSet\Control\SafeBoot\Minimal\PCMonitorAgent`
- `HKLM\SYSTEM\CurrentControlSet\Control\SafeBoot\Network\PCMonitorAgent`

The installer adds both and the uninstaller removes them. This matters because a standard user can reach Safe Mode
from the sign-in screen (Shift + Restart, then Startup Settings) without an admin password.

### Shows a message to the signed-in user

`WTSSendMessageW` (`wtsapi32.dll`), called from the service for one session, with `bWait = false`, so the service
never waits for the message to be closed. It's part of Windows itself, unlike `msg.exe`, which Windows Home doesn't
have. It also works in Safe Mode and Safe Mode with Networking (results below).

**Which session gets it:** the **session at the physical screen**, as given by `WTSGetActiveConsoleSessionId()`.
It must also be in the `WTSActive` state and have a user name.

- With **fast user switching**, that is whoever is using the PC now. A child's session that has been switched away
  from is disconnected and can't show anything anyway. A shutdown affects everyone, so the person at the screen is
  the one to warn.
- **Remote Desktop** sessions are ignored; a home PC rarely has it switched on.
- **Nobody signed in** (the sign-in screen): nothing is shown, and enforcement still happens on time. The agent
  records "not shown: nobody signed in". As today, a message from the hub is reported as `message_sent` only once it
  has really been shown.

The rule is one small, pure function (`SessionPicker`), with unit tests.

### Runs a program in the child's session (later)

This is for the countdown warnings and the status-only tray app.

- The service gets the user's token with `WTSQueryUserToken(sessionId)` (LocalSystem is allowed to), creates their
  environment with `CreateEnvironmentBlock`, and starts the helper with `CreateProcessAsUserW` on `winsta0\default`.
- The helper runs **as the child, never as SYSTEM**, so it can't be used to gain admin rights.
- The tray app also starts at every sign-in from `HKLM\Software\Microsoft\Windows\CurrentVersion\Run`.
- The child can end their own helper. The service notices, starts it again and logs it, and warnings fall back to
  `WTSSendMessage` in the meantime.

**How the helper talks to the service:** a named pipe `\\.\pipe\PCMonitor` that only the service can create.

- The service creates it at start-up with `FILE_FLAG_FIRST_PIPE_INSTANCE`. Its `PipeSecurity` gives SYSTEM full
  control and interactive users read and write only, without the right to create pipe instances. A standard user
  therefore can't set up a fake `PCMonitor` pipe.
- The helper checks that the pipe's server process (`GetNamedPipeServerProcessId`) is the service.
- The service identifies each helper by its process and session (`GetNamedPipeClientProcessId`,
  `ProcessIdToSessionId`). Anything a helper sends, such as "ask for more time", is a request, never a command.

### Shuts the PC down

```
InitiateShutdownW(NULL, message, gracePeriod,
    SHUTDOWN_POWEROFF | SHUTDOWN_FORCE_OTHERS | SHUTDOWN_FORCE_SELF,
    SHTDN_REASON_MAJOR_OTHER | SHTDN_REASON_FLAG_PLANNED)
```

This runs after the service turns on `SeShutdownPrivilege` in its own token (LocalSystem has the privilege, but it is
off by default). `AbortSystemShutdownW` cancels it. It does the same as today's `shutdown /s /f /t N`, without
starting a process. It isn't in the hello-world.

**Fast Startup:** with Windows' Fast Startup on, which is the default, "Shut down" hibernates session 0, and services
with it. When the PC is switched on again, the agent carries on rather than starting afresh. #16 and #17 must
therefore treat a resume (`SERVICE_CONTROL_POWEREVENT`) like a start-up, for example to give the warning and then
shut down when the PC is switched on outside allowed hours. A **restart** is always a full boot.

### Data folder (for #16)

The installer or the service creates `C:\ProgramData\PCMonitor` with **inheritance off, Administrators as owner, and
access for SYSTEM and Administrators only**.

Standard users can create folders in ProgramData, and today's SSH setup puts `message.txt` there. So if the folder
already exists, the agent doesn't trust it: it takes ownership and resets the permissions, removing any inherited or
extra entries, before using it. Anything else the agent writes there follows the same rule.

The hello-world writes nothing there; it logs only to the Windows event log. #16 built this: see
[0003-agent-local-state.md](0003-agent-local-state.md), which also covers links planted in the folder.

### One install, low memory, few dependencies, built in CI

Native AOT gives a single exe that needs no .NET runtime (figures above). CI's "Windows agent builds" job on
`windows-latest` does the following:

1. Checks the formatting, builds and runs the unit tests.
2. Publishes the Native AOT build and records its size and SHA-256. Run `scripts/publish-modes.ps1` without `-Modes`
   to compare all five modes again.
3. Uploads the build with the install scripts.

### TLS pinning (for #15)

At pairing, the agent saves the SHA-256 of the hub certificate's public key (SubjectPublicKeyInfo). From then on, it
accepts only that key, in `RemoteCertificateValidationCallback`. This works with the hub's self-signed certificate.
Pinning the key rather than the whole certificate lets the hub renew its certificate without pairing again. The
details are for #15. The hello-world has no network code.

### Antivirus and SmartScreen before code signing

SmartScreen checks only files that carry the "downloaded from the internet" mark (`Zone.Identifier`) when someone
opens them in Explorer. A copy made with scp has no mark, and the service is started by Windows, not opened by a
person. So SmartScreen matters for the **installer download** (#19), not for the running service. For the service,
the checks that matter are Defender and Smart App Control.

What happened with the unsigned hello-world on the test laptop:

| Check | Result |
|---|---|
| Defender real-time protection on | Yes (signatures from 13 December 2026) |
| Defender detections after copying, installing and running (`Get-MpThreatDetection`) | None, for any of the publish modes |
| Defender custom scan of the build folder | No detections, with all five builds in the folder |
| Smart App Control state (`HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy\VerifiedAndReputablePolicyState`: 0 off, 1 on, 2 evaluation) | **2, evaluation.** It watches but doesn't block, so the agent ran. Windows may turn it on by itself later, and then unsigned programs are blocked |
| SmartScreen: exe given the internet mark, opened from Explorer | "Windows protected your PC", application `smartscreen-test.exe`, **Unknown publisher**. **Run anyway** (under More info) worked. A downloaded unsigned installer will get the same warning |

If Smart App Control is on, it blocks unsigned programs outright, which would make code signing urgent.

## Enforcement model

- **The hub sends a precomputed list of allowed windows, as UTC instants.** Block is already taken out and extra
  time already added, so an agent that goes offline straight after a Block still enforces it. Today
  `allowed_intervals()` adds extra time but ignores Block (only `evaluate()` checks it), so #15 adds a hub function
  that applies both.
- **Commands are only for things with no time span**, such as a message.
- **The hub does all time-zone and daylight-saving work.** While the agent has a list, it doesn't need to know the
  time zone.
- **About 4 weeks ahead.** The hub sends about 4 weeks of windows at every check-in; today it looks 8 days ahead.
- **The weekly backup.** Saved with the list: each day's rule, holiday mode with its end date, the current Block
  with its end date if it has one, and the family's time zone (IANA name).
  - If the agent is offline long enough for the list to run out, it repeats the weekly schedule until it reaches
    the hub again. It never falls back to "always allowed" or "always blocked".
  - **Block (decided with the owner):** a dated Block ends on its date. An open-ended Block lasts until the PC
    reaches the hub again, even after the list runs out. This is the parent's explicit choice carried forward, not
    a fall-back to "always blocked".
  - The backup is the only place the rules exist on the agent, so it stays as small as possible. #17 tests it
    against `policy.py` with shared test cases generated from Python, including past-midnight windows and both
    clock changes.
  - The backup uses the **time zone from the hub, never the PC's own setting**, because standard users can change
    the PC's time zone. .NET converts the IANA name with ICU, which is part of Windows 10 and 11, so
    `InvariantGlobalization` stays off.
- **The warning settings are sent with the windows,** so warnings also work offline:
  - `warnings`: minutes before the end of allowed time;
  - `grace_seconds`: the countdown when the PC is switched on outside allowed hours;
  - `enforcement_enabled`: when it's off, the agent only monitors.

  The planned daily "finishing up" length joins these when that feature is built, so the agent can grant it offline.

This shape is for illustration only; #15 designs the real API:

```json
{
  "generated_at": "2026-12-15T16:00:00Z",
  "windows": [{"start": "2026-12-15T16:00:00Z", "end": "2026-12-15T21:00:00Z"}],
  "warnings": [15, 5, 1],
  "grace_seconds": 60,
  "enforcement_enabled": true,
  "backup": {"time_zone": "Europe/London", "schedule": {}, "holiday": {}, "block": {"active": false, "until": null}},
  "commands": [{"id": 1, "type": "message", "text": "Dinner in 10 minutes"}]
}
```

## Consequences

- There is a second toolchain (the .NET SDK) and a CI job on a Windows runner; the agent can't be built in the
  hub's Docker image. It lives in `agent/`; the Python checks and the Docker build leave that folder alone.
- The tray app and countdown window can't use WinForms under AOT. The issue that builds them decides between raw
  Win32 (small) and an untrimmed WinForms build (larger).
- Fast Startup means "switched on" isn't always a service start (see above).
- Future daily limits on signed-in time (roadmap Phase 3) need the agent to count time while offline. The list of
  windows doesn't cover that, so they will need their own design.

## Results on the test laptop

Tested on 15 December 2026 on the test laptop: Windows 11 **Pro** 22H2 (10.0.22621), with `Child` a standard user.
The service was installed from CI run 49443683704 after its build hash was checked. `WTSSendMessage` is part of
Windows Home too, but this laptop isn't Home, so the Home checks are left to #17 ("Warnings and messages show for
`Child` on Windows Home").


| Check | Result |
|---|---|
| Starts on boot (event-log start time compared with `LastBootUpTime`) | Yes: Windows started at 01:20:30 and the service at 01:20:56, **26 seconds** later |
| Message reaches `Child` (standard user) | Yes: shown to `Child` in session 2, seen on screen |
| Fast user switching: message goes to the session at the screen | Yes: `Admin` (session 1), then **Switch user** to `Child` (session 2); both got the message once, and nothing more on switching back. `Child`'s switched-away session showed as disconnected |
| Restarts after its process is killed | Yes: `Stop-Process -Force`, back **5.1 s** later; the System log records the recovery action |
| Starts in Safe Mode, and the message reaches `Child` | Yes: started 13 seconds after boot; message shown to `Child` and seen on screen |
| Starts in Safe Mode with Networking, and the message reaches `Child` | Yes: started 14 seconds after boot (`SafeBoot\Option\OptionValue` = 2, checked on screen); message shown to `Child` and seen on screen. `WTSSendMessage` works in both Safe Modes, so no fallback is needed |
| Uninstall leaves nothing behind | Yes: no service, process, Safe Mode keys, event-log source, `C:\Program Files\PC Monitor` or `C:\ProgramData\PCMonitor` |

## Open questions (not decided here)

- Installer technology (#19)
- How the agent updates itself
- Code signing
- The hub API and pairing (#15)
