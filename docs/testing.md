# Testing on the test laptop

Anything that runs on Windows is tested on a spare laptop, controlled by its own **test hub**. Never use the
everyday development PC, the real hub or the real child's PC.

| Part | What it is |
|---|---|
| Development PC | Where code is written and built. Reaches the laptop with `ssh test-pc-pro` or `ssh test-pc-home`. Nothing of PC Monitor is installed on it |
| Test laptop | A spare laptop with two Windows 11 installs, Pro (`pc-monitor-test-pro`) and Home (`pc-monitor-test-home`), each with an `Admin` account and a throwaway `Child` account |
| Test hub | A second PC Monitor in Docker on the Docker machine, on port **8081** (dashboard) and **8444** (agent API, HTTPS), managing only the test laptop |

## Safety rules

- `Child` is the only account that may be demoted, locked out or graduated.
- Make a restore point before the first install of each new build.
- The test hub's settings contain only the test laptop's address, and it has its own SSH key and ntfy topic.
- Don't keep anything on the laptop that you'd mind losing.

## 1. Set up the laptop

The laptop has **two Windows 11 installs side by side: Pro and Home**. Messages and warnings have to work without
the Pro features, so the agent is tested on both. Each install is set up as below, with its own accounts, SSH keys,
builds folder and agent. [Two Windows](#two-windows-pro-and-home) explains how to switch between them.

### Network and power

1. In your router, add a DHCP reservation so the laptop always gets the same IP address. It must be on the same
   network as the Docker machine. A cable is best; on Wi-Fi, turn **Random hardware addresses** off.
2. In **Settings → Network & internet**, set the network to **Private**.
3. Stop it sleeping while plugged in, including when the lid is closed. In PowerShell as administrator:

   ```powershell
   powercfg /change standby-timeout-ac 0
   powercfg /change hibernate-timeout-ac 0
   powercfg /setacvalueindex SCHEME_CURRENT SUB_BUTTONS LIDACTION 0
   powercfg /setactive SCHEME_CURRENT
   ```
4. **Start → Shut down doesn't reliably switch the test laptop off.** It dips into Modern Standby and comes back,
   with or without PC Monitor (see 0004). For a full shutdown, use `shutdown /s /t 0` (over SSH, or in a Command
   Prompt) or hold the power button.

### Accounts

Name the install `pc-monitor-test-pro` or `pc-monitor-test-home` (**Settings → System → About → Rename this PC**). Sign in with a **local**
administrator account called `Admin`, with a password you don't use anywhere else. Then, in PowerShell as
administrator, create the child account as a standard user:

```powershell
$password = Read-Host -AsSecureString "Password for Child"
New-LocalUser -Name Child -Password $password
Add-LocalGroupMember -SID S-1-5-32-545 -Member Child    # Users
```

Sign in as `Child` once, so Windows creates the profile. Some tests need `Child` to **start** as an
administrator (for example, to check that the installer demotes it):

```powershell
Add-LocalGroupMember -SID S-1-5-32-544 -Member Child    # make Child an administrator
Remove-LocalGroupMember -SID S-1-5-32-544 -Member Child # make Child a standard user again
```

A change of account type takes effect the next time `Child` signs in.

`Child` needs a password, so that start-up behaves as it does for a real child: the laptop stops at the sign-in
screen, with nobody signed in, until `Child` signs in. If `Child` was made without one:

```powershell
Set-LocalUser -Name Child -Password (Read-Host -AsSecureString "Password for Child")
```

### OpenSSH Server

In PowerShell as administrator:

```powershell
Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0
Set-Service sshd -StartupType Automatic
Start-Service sshd
```

### Keys

Two machines log in to each install, each with its own key: the development PC and the test hub. The development PC
has one key per install, so the `administrators_authorized_keys` of each shows which is which.

**On the development PC** (press Enter twice for no passphrase, so tools can use the key unattended). For the Pro
install, and again with `home` for the Home one:

```powershell
ssh-keygen -t ed25519 -f $HOME\.ssh\pc_monitor_test_pro -C pc-monitor-test-pro-dev
Get-Content $HOME\.ssh\pc_monitor_test_pro.pub
```

**On the Docker machine**, get a separate copy of the project for the test hub. Keep it apart from the real hub's
folder, so that trying out a branch never changes what the real hub is built from:

```bash
git clone https://github.com/riddlerrr-dev/PC-Monitor.git PC-Monitor-TEST
cd PC-Monitor-TEST
mkdir -p test-data/ssh
ssh-keygen -t ed25519 -f test-data/ssh/id_ed25519 -N "" -C pc-monitor-test-hub
cat test-data/ssh/id_ed25519.pub
```

**On each install**, in PowerShell as administrator, add the development PC's key for that install and the test
hub's key. `Admin` is an administrator, so Windows reads its keys from this file only:

```powershell
$keys = "$env:ProgramData\ssh\administrators_authorized_keys"
Add-Content -Encoding ascii -Path $keys -Value 'ssh-ed25519 AAAA...development PC... pc-monitor-test-pro-dev'
Add-Content -Encoding ascii -Path $keys -Value 'ssh-ed25519 AAAA...test hub... pc-monitor-test-hub'
icacls.exe $keys /inheritance:r /grant "*S-1-5-32-544:F" /grant "*S-1-5-18:F"
```

### `ssh test-pc-pro` and `ssh test-pc-home` from the development PC

Both installs use the same network card, so they get the same IP address (turn **Random hardware addresses** off in
each), but each has its own SSH host key. Each gets its own name, with a `HostKeyAlias` so that `known_hosts` keeps
the two keys apart instead of warning that the key has changed. Add this to `C:\Users\<you>\.ssh\config` (a file
named just `config`, not `config.txt`), using the laptop's address:

```
Host test-pc-pro pc-monitor-test-pro
    HostName 192.168.1.60
    HostKeyAlias pc-monitor-test-pro
    User Admin
    IdentityFile ~/.ssh/pc_monitor_test_pro
    IdentitiesOnly yes

Host test-pc-home pc-monitor-test-home
    HostName 192.168.1.60
    HostKeyAlias pc-monitor-test-home
    User Admin
    IdentityFile ~/.ssh/pc_monitor_test_home
    IdentitiesOnly yes
```

On the install, show its host key fingerprint:

```powershell
ssh-keygen -lf C:\ProgramData\ssh\ssh_host_ed25519_key.pub
```

Then connect from the development PC. Type `yes` only if the `SHA256:...` fingerprint it shows is the same:

```powershell
ssh test-pc-pro hostname
```

It should print `pc-monitor-test-pro` without asking for a password. If it asks for a password, run
`ssh -v test-pc-pro hostname`: it should say `Offering public key: ...pc_monitor_test_pro`. If it tries only the default
key names (`id_rsa`, `id_ed25519` and so on), the `config` entry isn't being used. Only the Windows that is running
answers; a host key warning on the other name means the other Windows is running.

Once that works, turn password logins off. On the install, open `C:\ProgramData\ssh\sshd_config` in Notepad as
administrator, add `PasswordAuthentication no` as the **first line**, save, and run `Restart-Service sshd`. Check the
`ssh` command still works.

### Two Windows: Pro and Home

**Switching.** At start-up the boot menu lists both installs. To choose without being at the laptop, over SSH:

```powershell
bcdedit.exe /enum /v                      # each install's identifier and description
bcdedit.exe /bootsequence <identifier>    # start the other Windows once, at the next restart
shutdown.exe /r /t 5
bcdedit.exe /default <identifier>         # or: make it the one that starts by default
```

**One paired at a time.** The test hub has one paired PC. To test the other Windows, press **Unpair** in
**Settings → Paired PC**, then pair that Windows with a new code. The install that was unpaired keeps enforcing
its saved plan (the hub now refuses it). If its clock is ever found set back, it stays outside allowed hours
until it reaches a hub that accepts it. So when you go back to it, pair it again first, or remove its agent.

**The test hub's SSH** keeps one host key for the laptop's address (`test-data/known_hosts`). With `DRY_RUN=true` it
doesn't log in, so this only matters with dry run off: then repeat the `ssh-keyscan` step in section 2 for whichever
install is running.

### Restore point

Each install has its own restore points. On the install, search for **Create a restore point**, choose drive C:, press **Configure** and turn protection on,
then press **Create**. Name it "Clean test laptop".

## 2. Set up the test hub

On the Docker machine, in the `PC-Monitor-TEST` folder:

```bash
cp .env.test.example .env.test
nano .env.test                                   # set PC_HOST to the laptop's IP address
ssh-keyscan -t ed25519 192.168.1.60 > test-data/known_hosts
ssh-keygen -lf test-data/known_hosts             # must match the laptop's fingerprint from above
ssh -i test-data/ssh/id_ed25519 -o UserKnownHostsFile=test-data/known_hosts Admin@192.168.1.60 whoami
docker compose -f docker-compose.test.yml up -d --build
```

The test hub is always marked as one: `docker-compose.test.yml` sets `INSTANCE_LABEL=TEST`, so it has a yellow
banner, "TEST" in the title and taped icons. If you don't see them, you're on the real hub. A phone bookmark made
before this needs deleting and adding again to pick up the icon.

**Always include `-f docker-compose.test.yml`.** Without it, Docker Compose reads the real hub's file instead.

Then open `http://<docker-machine-ip>:8081`, create the admin account, and:

1. In **Settings → Phone notifications**, use a new ntfy topic, different from the real one, such as
   `https://ntfy.sh/pcmonitor-test-` followed by a long random string. Press **Send test notification**.
2. With `DRY_RUN=true`, the hub only logs what it would send, so it doesn't test SSH. Before you turn it off,
   set the test hub's schedule to allow the whole day (or turn enforcement off), or it may shut the laptop down
   straight away. Then set `DRY_RUN=false` in `.env.test`, run the `up` command again, and check
   **Settings → Connection** shows the host key as "saved" and the status card says SSH is working.
3. **While the agent is being tested (#17 onwards), set `DRY_RUN=true` again**, so that SSH and the agent don't both
   shut the laptop down. Don't turn **Enforcement** off instead: that setting goes to the agent too, which would then
   only monitor. Until #18 both the hub and the agent log events, so the test hub's log has some twice (one from
   each). That is expected.

Browsers share sign-ins between ports on the same machine, so signing in to one hub signs you out of the other. Use
a private window or a second browser profile for the test hub.

### Day to day

```bash
docker compose -f docker-compose.test.yml logs -f        # watch the log
docker compose -f docker-compose.test.yml down           # stop the test hub
git fetch && git switch <branch> && git pull             # try a branch...
docker compose -f docker-compose.test.yml up -d --build  # ...then rebuild
```

### Check it leaves the real hub alone

Do this the first time, on the Docker machine:

1. Before starting the test hub, run `docker ps` and note the real hub's container ID and how long it has been up.
2. Start the test hub.
3. `docker ps` shows the same ID for `pc-monitor`, still up since before, and a new `pc-monitor-test`.
4. `docker compose ls` lists `pc-monitor-test` as its own project.
5. `curl http://localhost:8080/api/health` and `curl http://localhost:8081/api/health` both answer. (If the real
   hub uses another port, use that instead of 8080.)

### The agent port and the test client (issue #15)

The test hub's agent API is on HTTPS port **8444** (`docker-compose.test.yml` sets `AGENT_PORT`; the real hub uses
8443). Both hubs share the Docker machine's network, so they can't share a port. If the Docker machine has a
firewall, it must let the development PC reach 8444.

On the Docker machine, `curl -sk -X POST https://localhost:8444/agent/v1/checkin` should answer 401 (HTTPS works,
and no token was given). **Settings → Paired PC** on the test hub shows the hub key's fingerprint.

`scripts/agent_client.py` plays the part of the agent until #16 builds it. Run it from the development PC against
the **test hub only**:

```powershell
$hub = "https://<docker-machine-ip>:8444"
$state = "$env:TEMP\agent-client-test.json"                 # its pin and token; never commit it
uv run python scripts/agent_client.py --hub $hub --state $state pair <code from Settings → Paired PC>
uv run python scripts/agent_client.py --state $state checkin      # prints the windows and settings it was sent
uv run python scripts/agent_client.py --state $state event power_on "Test client: turned on"
# Unpair it in Settings → Paired PC, then:
uv run python scripts/agent_client.py --state $state checkin      # now refused: "The hub said 401"
Remove-Item $state
```

After `checkin`, the card shows version `0.0.1-test` and the time it last checked in, and the event appears in the
log. `pair` prints the key it pinned, which should match the fingerprint in Settings (ignoring case and spaces).

## 3. Copy builds to the laptop

Builds go in `C:\ProgramData\PCMonitorBuilds`, which only administrators can change. Don't use a new folder directly
under `C:\` (such as `C:\PCMonitorBuilds`): it inherits permissions that let any signed-in user add and change
files, so `Child` could swap a build before it is installed.

**First time only**, on each install in PowerShell as administrator (over `ssh test-pc-pro` or `ssh test-pc-home`,
type `powershell` first):

```powershell
$builds = "$env:ProgramData\PCMonitorBuilds"
New-Item -ItemType Directory -Force -Path $builds | Out-Null
icacls.exe $builds /setowner "*S-1-5-32-544" /T /C     # owner Administrators, even if it already existed
icacls.exe $builds /reset /T /C                        # drop any permissions someone else added
icacls.exe $builds /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F"
icacls.exe $builds                                     # only SYSTEM and Administrators
(Get-Acl $builds).Owner                                # BUILTIN\Administrators
```

**Each build** comes from a CI run (the **Windows agent builds** job), never from the development PC. On the
development PC:

```powershell
$run = <run id>                                        # from the Actions page or: gh run list -b <branch>
gh run download $run -n agent -D "$env:TEMP\agent-$run"
scp -r "$env:TEMP\agent-$run" test-pc-pro:C:/ProgramData/PCMonitorBuilds/    # or test-pc-home
Remove-Item -Recurse "$env:TEMP\agent-$run"
```

The run's summary on GitHub has a table with each build's **build hash** (the SHA-256 of its `SHA256SUMS` file,
which lists every file in the build). Copy it from GitHub, not from the laptop. On the laptop, `Get-FileHash` of
that `SHA256SUMS` must give the same value, and the install script checks it again, along with every file.

Ask for a restore point before installing a new build for the first time. Installs and checks are run over
`ssh test-pc-pro` or `ssh test-pc-home`. Anything that appears on screen, such as a warning or a message, has to be watched on the laptop
while signed in as `Child`.

The hub can really shut the laptop down, which ends any SSH session. Be ready to switch it on again by hand.

## 4. The agent service (issues #16 and #17)

The agent is a Windows service, `PCMonitorAgent`, running as SYSTEM. It pairs with the test hub, checks in about every
30 seconds, and keeps a copy of the plan in `C:\ProgramData\PCMonitor`, which only SYSTEM and administrators can open.
Since #17 it enforces the allowed hours itself, online and offline: warnings, the countdown, shutdown and messages from
the hub. Keep the test hub on `DRY_RUN=true` while it is installed ([section 2](#2-set-up-the-test-hub)). How it works
is in [0003-agent-local-state.md](decisions/0003-agent-local-state.md) and
[0004-agent-enforcement.md](decisions/0004-agent-enforcement.md).

**It can shut the laptop down at any time** the test hub's schedule doesn't allow, including straight after the
install. Set the test hub's schedule to allow the whole day before installing, and change it only for a test.

It logs important things to the Windows **Application** event log (source `PCMonitorAgent`) and more detail to
`C:\ProgramData\PCMonitor\logs\agent.log`. Both are readable only by administrators:

```powershell
Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'PCMonitorAgent' } -MaxEvents 20 |
    Format-List TimeCreated, Message
Get-Content C:\ProgramData\PCMonitor\logs\agent.log -Tail 30
```

### Install

In PowerShell as administrator on the laptop, in the build's folder:

```powershell
cd C:\ProgramData\PCMonitorBuilds\agent-<run id>
(Get-FileHash .\aot\SHA256SUMS).Hash                   # must match the "aot" build hash on GitHub
powershell -ExecutionPolicy Bypass -File .\install-agent.ps1 -BuildFolder .\aot -Sha256 <aot build hash from GitHub>
```

The script refuses to install if any file doesn't match, or if the build or the scripts are in a folder that anyone
other than an administrator can change. It sets who may control the service and checks it took. It then checks the
agent has locked its data folder down, and ends by showing:

- `sc qc`: the path must start with `"`;
- the restart-on-failure settings and the service's permissions;
- the two Safe Mode keys;
- the data folder's permissions: only `NT AUTHORITY\SYSTEM` and `BUILTIN\Administrators`.

### Upgrade

To try a new build without pairing again, replace the installed one and keep the data folder:

```powershell
cd C:\ProgramData\PCMonitorBuilds\agent-<run id>
(Get-FileHash .\aot\SHA256SUMS).Hash                   # must match the "aot" build hash on GitHub
powershell -ExecutionPolicy Bypass -File .\install-agent.ps1 -BuildFolder .\aot -Sha256 <aot build hash> -Upgrade
```

It makes the same checks as an install, stops the service, replaces the program files, checks the exe's hash again
and starts it. The pairing, plan, trusted time and waiting events are kept, and so are the service's permissions and
the Safe Mode keys, which it checks. The event log then says "The agent restarted while the PC was on", and the test
hub gets no "PC turned on" event. A new install (without `-Upgrade`) still needs `uninstall-agent.ps1` first.

### Pair

1. If `scripts/agent_client.py` is still paired with the test hub (section 2), press **Unpair** in
   **Settings → Paired PC** first: the hub has one paired PC at a time.
2. Press **Pair a PC** and note the code.
3. On the laptop, in PowerShell as administrator, in the build's folder:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\pair.ps1 -Hub <docker-machine-ip> -Port 8444 -Code <code>
   ```

   It prints "Paired with the hub at …" and the hub's key, which must match the fingerprint in Settings. Within a
   minute the card shows the agent's version (such as `0.1.0+1a2b3c4`) and a last check-in under a minute old.

Only administrators can pair: the script writes a request into the locked data folder, and the service picks it up.
Errors are explained in plain words. "This hub already has a paired PC" means another PC must be unpaired in Settings
first.

### Change the hub's address

If the Docker machine's IP address changes, no new pairing is needed:

```powershell
powershell -ExecutionPolicy Bypass -File .\pair.ps1 -Hub <new address> -Port 8444 -ChangeAddress
```

The agent saves the new address only if the hub there has the key it paired with. To try it without changing any IP
address, switch between the Docker machine's IP address and its name (if the laptop can resolve it). Then try a port
where nothing listens, such as `-Port 9999`: it must answer "Couldn't reach … The address wasn't changed".

### Checks

At the laptop, `Child` (a standard user) is signed in. The other steps are over SSH as `Admin`.

1. **`Child` can't touch it.** Signed in as `Child`, in PowerShell:

   ```powershell
   Get-ChildItem C:\ProgramData\PCMonitor                       # access denied
   Set-Content C:\ProgramData\PCMonitor\pair-request.json x     # access denied: Child can't start pairing
   sc.exe stop PCMonitorAgent                                   # [SC] OpenService FAILED 5: Access is denied
   Stop-Service PCMonitorAgent                                  # cannot open the service
   sc.exe config PCMonitorAgent start= disabled                 # access denied
   sc.exe delete PCMonitorAgent                                 # access denied
   ```

   `pair.ps1` refuses with "Run this as an administrator". In the **Services** app, Stop, Pause and the startup type
   are greyed out or refused. In **Task Manager → Details**, **End task** on `PCMonitor.Agent.exe` is refused.

2. **A folder planted before install is taken back.** Do this **before** installing (uninstall first if needed). Over
   SSH as `Admin`, make the folder as `Child` would: owned by `Child`, with full control. Plant a `pairing.json` for
   a hub that doesn't exist, and a junction to a scratch folder with a canary file in it:

   ```powershell
   $data = "$env:ProgramData\PCMonitor"; $scratch = "$env:ProgramData\PCMonitorCanary"
   New-Item -ItemType Directory -Force -Path $data, $scratch | Out-Null
   Set-Content "$scratch\canary.txt" 'canary'
   $before = (Get-Acl "$scratch\canary.txt").Sddl, (Get-Acl $scratch).Sddl
   icacls.exe $data /setowner Child
   icacls.exe $data /grant "Child:(OI)(CI)F"
   Set-Content "$data\pairing.json" ('{"host":"192.0.2.1","port":8444,"pin":"' + ('a' * 64) + '","agent_id":1,"token":"' + ('T' * 43) + '"}')
   icacls.exe "$data\pairing.json" /setowner Child    # what Child makes is owned by Child, not Administrators
   cmd /c mklink /J "$data\junction" $scratch
   ```

   Install. Then check:

   - `icacls $data` shows only SYSTEM and Administrators, and `Get-ChildItem $data` shows only `logs` and the agent's
     own files (such as `time.json` and `events.json`), never `pairing.json` or `junction`.
   - The event log says the folder "wasn't secure, so it was locked down and everything in it not owned by SYSTEM or
     Administrators was deleted", then "Loaded: not paired". It never tried 192.0.2.1.
   - `Get-Content "$scratch\canary.txt"` still says `canary`, and `(Get-Acl "$scratch\canary.txt").Sddl,
     (Get-Acl $scratch).Sddl` are the same as `$before`.

   Afterwards `Remove-Item -Recurse $scratch`, and pair as above.
3. **Restart.** `shutdown.exe /r /t 5`. After it's back, the event log has "started (normally)" and "Checked in with
   the hub" within a minute of `(Get-CimInstance Win32_OperatingSystem).LastBootUpTime`, and the card's last check-in
   is fresh.
4. **Shut down with Fast Startup on.**

   ```powershell
   (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Power').HiberbootEnabled   # 1 = on
   ```

   At the laptop, use **Start → Power → Shut down**, wait, and switch it on again. The service resumes rather than
   starting afresh: there is no new "started" event. The local log says "Checking in soon: resume", and the event
   log has "Checked in with the hub" within a minute.
5. **Safe Mode**, with a one-time boot entry, so the restart afterwards goes back to normal by itself. Over SSH:

   ```powershell
   $out = bcdedit.exe /copy "{current}" /d "PC Monitor Safe Mode test" | Out-String
   $entry = [regex]::Match($out, '\{[0-9a-fA-F-]{36}\}').Value
   bcdedit.exe /set $entry safeboot minimal
   bcdedit.exe /bootsequence $entry
   shutdown.exe /r /t 5
   ```

   Wait a few minutes in Safe Mode, then restart from the Start menu. Back over SSH, the local log shows "started (in
   Safe Mode)", the saved plan loaded, "Can't listen for network changes" once, failed check-ins with growing waits,
   and no repeated start-ups (the event log has one "Service started successfully" for the Safe Mode boot). Repeat with
   `bcdedit.exe /set $entry safeboot network` and `/bootsequence $entry`. This time the log shows "started (in Safe
   Mode with Networking)" and "Checked in". Wi-Fi doesn't come up in Safe Mode, so this needs an Ethernet cable
   (through the USB dock, the laptop gets another address; `Resolve-DnsName pc-monitor-test-pro` finds it). Without one
   the agent just keeps retrying, as in plain Safe Mode. Afterwards, `bcdedit.exe /delete $entry`.
6. **Network cable out.** Note `(Get-Process PCMonitor.Agent).StartTime`. Unplug the cable (and turn Wi-Fi off) for
   about 5 minutes, then plug it back in. The local log shows the waits growing (15, 30, 60, 120, 240 seconds), then a
   check-in within a minute of reconnecting; the card's last check-in is fresh. `StartTime` is unchanged, so it
   neither crashed nor restarted.
7. **Unpair, then pair again.** Press **Unpair** in Settings. Within 30 seconds the event log says the hub "no longer
   accepts this PC". `Test-Path C:\ProgramData\PCMonitor\pairing.json, C:\ProgramData\PCMonitor\plan.json` are both
   `True`, and `Get-Service PCMonitorAgent` is **Running**. Pair again with a new code: it says "Paired … as PC
   <new number>", and the card shows the new pairing checking in.
8. **No secrets in the logs.** After the checks above, over SSH as `Admin`. This reads the current token without
   printing it, then searches for it and for every code used:

   ```powershell
   $token = (Get-Content C:\ProgramData\PCMonitor\pairing.json -Raw | ConvertFrom-Json).token
   $secrets = @($token, '<code 1>', '<code 2>')
   Select-String -Path C:\ProgramData\PCMonitor\logs\*.log -SimpleMatch -Pattern $secrets -List   # nothing
   Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'PCMonitorAgent' } |
       Where-Object { $m = $_.Message; $secrets | Where-Object { $m.Contains($_) } } | Measure-Object   # Count 0
   Remove-Variable token, secrets
   ```

The checks from #14 still apply to any new build: memory (`Get-Process PCMonitor.Agent | Select-Object
WorkingSet64, PrivateMemorySize64`), antivirus (`Get-MpThreatDetection`), and `verify-build.ps1` refusing a build
folder owned by `Child`.

### Enforcement checks (issue #17)

Before starting: the test hub is on `DRY_RUN=true`, `Child` has a password, and the agent is upgraded to the build
being tested and paired. Set the test hub's warnings to 15, 5 and 1 minutes. For each check, change the test hub's
schedule (or press Block) so that the laptop is just inside or just outside its allowed time, and put it back
afterwards. Anything on screen is watched at the laptop, signed in as `Child`.

The agent logs each event it reports as "Event <type>: …" in `agent.log`. The test hub shows them in its log, and
events sent after reconnecting are marked "reported late". To see the waiting events without the token:

```powershell
(Get-Content C:\ProgramData\PCMonitor\events.json -Raw | ConvertFrom-Json).events | Format-Table time, type, message
```

**Queuing a message.** The dashboard can't send messages to the agent until #18. On the Docker machine, this queues
one for the paired PC, valid for an hour:

```bash
docker compose -f docker-compose.test.yml exec pc-monitor python -c "
import time; from app.db import Database
db = Database('/data/pcmonitor.db'); pc = db.paired_agents()[0]['id']; now = int(time.time())
print(db.queue_command(pc, 'message', 'Test message from the test hub', 'admin', now, now + 3600))"
```

1. **Warnings and extra time (online).** Set the end of today's allowed time to about 20 minutes from now. Warnings
   appear at 15, 5 and 1 minutes ("This PC will shut down in 5 minutes (at 21:00). Save your work now."), and the
   laptop shuts down at the end. Each box closes by itself when the next warning is due (this checks that the message
   timeout works without waiting for an answer). Only the agent's boxes appear, never Windows' own "You're about to
   be signed out" notice: the agent sends the shutdown itself at the end. Repeat, and give 15 minutes of extra time
   after the 5-minute warning: the local log says "Cancelled the pending shutdown", and warnings start again for the
   new end. (The box already on screen stays until its own timeout.) Also press **Block** and then **Unblock** within
   the countdown: the laptop stays on.
2. **Block and a message (online).** Press **Block**: within about a minute the countdown message shows, and the
   laptop shuts down after the countdown (`grace_seconds`). Unblock, start it again, and queue a message: it shows
   once for `Child`, the local log says "Message <id> from the hub: shown", and the command is acknowledged (it
   doesn't show again at the next check-ins). Queue another while nobody is signed in: it is acknowledged as not shown.

   **Unblock at the last moment:** press Block and, when the countdown box shows about 10 seconds left (count from
   when it appeared), press **Unblock**. The laptop stays on, the local log says "Cancelled the pending shutdown: now
   allowed" within about 5 seconds of the Unblock, and a box says "Shutdown cancelled. This PC can stay on…" on top of
   the countdown box (which stays until its own time runs out: Windows can't close it early). The same with extra
   time in the last minute before the end of the allowed time: "Shutdown cancelled. This PC can stay on until …".
3. **`shutdown /a` doesn't stop it.** During a countdown, as `Child` in a Command Prompt: `shutdown /a`. It answers
   that no shutdown is in progress (the agent hasn't scheduled one: it sends the shutdown itself when the countdown
   ends), and the laptop goes off on time.
4. **Offline: switched on outside allowed hours.** Turn Wi-Fi off at the laptop (and unplug the cable, if one is in).
   Set the schedule so that now isn't allowed (the agent only learns this while online, so set it first and wait for
   a check-in, then go offline). Then:
   - a full shutdown (`shutdown /s /t 0`), then switch it on: the countdown, then shutdown;
   - the same after **Start → Power → Shut down** with Fast Startup on (a resume, not a fresh start). Check it
     really was one: `Get-WinEvent -FilterHashtable @{LogName='System'; Id=27} -MaxEvents 1` says "boot type was
     0x1" after a Fast Startup boot and 0x0 after a full start. On the test laptop it is always 0x0 (see 0004);
   - the same after sleep (**Start → Power → Sleep**, then wake it);
   - sleep *during* the countdown, then wake it: the countdown carries on rather than starting again ("Woke during
     the countdown: carrying on with it" in the local log, and no second "PC turned on…" event), and the box shows the
     time left (at least 30 seconds), whether or not Windows asks for a password on waking;
   - **Modern Standby** (`powercfg /a` lists "Standby (S0 Low Power Idle)"; the local log says "Modern Standby: waking
     is noticed by the screen turning on" at start): online, put it to sleep during allowed time, with the end of the
     allowed time a few minutes away, and wake it after the end. The countdown shows, the test hub gets "PC turned on
     or woke from sleep outside allowed hours", and only one such event per wake. Then three checks in allowed time,
     each in the local log (debug lines):
     - a real sleep of a minute or more: "Windows was in standby: woke", and one "PC turned on or woke from sleep";
     - Start → Shut down (on the test laptop it dips into standby and comes back): "too short to be a sleep", and no
       power-on event;
     - the screen going off on its own: set **Turn off my screen** to 1 minute (`powercfg /change
       monitor-timeout-dc 1`, and `-ac`), leave it alone for 2 minutes, then move the mouse. On the test laptop this
       is Modern Standby too (event 506, "Idle Timeout"), so it is a wake ("Windows was in standby: woke"). A PC that
       stays awake with the screen off logs "Windows didn't go into standby … not a wake" instead. Set the timeout
       back afterwards.

   Turn Wi-Fi on again: the test hub gets the "PC turned on…" and "Shutdown sent" events, marked "reported late",
   with the times they happened.
5. **Offline: the end of the allowed time.** Set the end to about 20 minutes away, wait for a check-in, then go
   offline. Warnings and the shutdown happen as in check 1.
6. **The clock set back.**
   - *From `Admin`, online:* over SSH, `Set-Date (Get-Date).AddHours(-3)`. Nothing changes for enforcement: no extra
     time, and warnings come at the same moments. The test hub gets one "PC clock was wrong" event. Put it right
     with `w32tm /resync` (or by hand).
   - *In the BIOS, offline:* with Wi-Fi off, do a full shutdown, set the BIOS clock back a day, and start. The PC
     counts as outside allowed hours ("its clock looked wrong"): the countdown, then shutdown. Back online, the test
     hub gets "PC clock was … behind …" and the power-on event, and the local log says "its time is trusted again".
   - *In the BIOS, online (as a flat clock battery would):* the same with Wi-Fi on. The local log says it is
     "waiting up to 3 minutes for the hub's time"; the hub answers, and there's no countdown if the time is allowed.
   - *In the BIOS across Fast Startup, offline:* Wi-Fi off, **Start → Power → Shut down**, set the BIOS clock back a
     day, start. Write down what happens (countdown or not) for 0004: it shows whether Windows' counter kept counting
     through Fast Startup.

   Set the BIOS clock right afterwards.
7. **The counter.** Each time in check 6, compare the counter with the clock before shutting down and after
   starting again, over SSH. The counter is what the agent trusts. It should go on counting through sleep and Fast
   Startup, and start again from zero after a full shutdown:

   ```powershell
   Add-Type -Name K -Namespace W -MemberDefinition '[DllImport("kernel32.dll")] public static extern ulong GetTickCount64();'
   "{0:u}  {1:n0} ms since Windows started" -f (Get-Date).ToUniversalTime(), [W.K]::GetTickCount64()
   ```
8. **Upgrade in the middle of a session.** [Upgrade](#upgrade) to the same build while signed in: "The agent
   restarted while the PC was on" in the event log, no "PC turned on" event in the test hub, and enforcement carries
   on (a Block given afterwards still leads to the countdown).
9. **Safe Mode.** With now outside allowed hours, start plain Safe Mode (check 5 of [Checks](#checks)). With no
   network, the saved plan is used: the countdown, then shutdown. If the local log says "Windows can't find the time
   zone", write down the offset it used.
10. **A request on a loosened folder, or from the wrong owner.** Over SSH as `Admin`:

    ```powershell
    $data = "$env:ProgramData\PCMonitor"
    icacls.exe $data /grant "Child:(OI)(CI)F" > $null; Set-Content "$data\pair-request.json" '{"id":"r1","action":"pair","host":"192.0.2.1","port":8444,"code":"123456"}'
    ```

    Within a few seconds the event log says the request "was found while the data folder wasn't locked down … deleted
    unread", `icacls $data` shows only SYSTEM and Administrators again, and the hub at 192.0.2.1 is never tried. Then,
    with the folder locked, a request owned by `Child` (given its owner before it is moved into place, so the agent
    never sees it otherwise):

    ```powershell
    $t = "$data\request.tmp"; Set-Content $t '{"id":"r2","action":"pair","host":"192.0.2.1","port":8444,"code":"123456"}'
    icacls.exe $t /setowner Child > $null; Move-Item $t "$data\pair-request.json"
    ```

    The log says the request was refused because it "isn't owned by SYSTEM or Administrators", and it was deleted.
11. **A deleted file is written back.** `Remove-Item C:\ProgramData\PCMonitor\time.json`. Within 30 seconds, even
    offline, it is back and the log says "time.json was missing or not the agent's own, so it was written again from
    memory".
12. **The log after a day.** `Select-String -Path C:\ProgramData\PCMonitor\logs\agent.log -Pattern 'plan'` has
    "Got a plan" once and "The plan changed: …" only when a setting was changed, not a line every 30 seconds.
13. **Signing in or unlocking during a countdown or the warnings.** Each box that is due is shown again to whoever
    comes to the screen, with the time left:
    - Make now outside allowed hours and switch the laptop on. Nothing shows at the sign-in screen. Sign in as `Child`
      about 20 seconds into the countdown: the box appears with the seconds left ("Shutting down in 40 seconds"), and
      the laptop goes off on time.
    - The same, but sign in with under 30 seconds left: the box says 30 seconds, the local log says "put the
      shutdown back to …", and the laptop goes off about 30 seconds after signing in, not before.
    - Press Block, lock the screen (Windows key + L) at once, and unlock it again about 20 seconds later: the box
      shows again with the seconds left. Unblock.
    - With a warning showing, lock the screen and unlock it a minute later: the box shows again with the minutes left
      until the same end time, and the test hub gets no new warning event.
    - Press Block and wait for the countdown, then switch the laptop off (or let it shut down). Press Unblock, switch
      it on and sign in as `Child`: no box at all, and the test hub gets "PC turned on", not "while blocked".
14. **Windows Home.** Switch to the Home install ([Two Windows](#two-windows-pro-and-home)), pair it instead of the
    Pro one, and repeat checks 1, 2 and 13: the warnings, the countdown and a message show for `Child`, and the
    shutdown happens.

### Remove

```powershell
powershell -ExecutionPolicy Bypass -File .\uninstall-agent.ps1
cd \; Remove-Item -Recurse C:\ProgramData\PCMonitorBuilds\agent-<run id>
```

The uninstall script stops and deletes the service, and removes the Safe Mode keys, the event-log source,
`C:\Program Files\PC Monitor` and the data folder with its token. It then checks that none of them is left. Press
**Unpair** in Settings as well, so the hub forgets the PC.

## 5. Reset

Reset only what the last test changed.

**Test hub** (on the Docker machine). This erases its history, accounts and settings, but keeps its SSH key and the
laptop's host key:

```bash
docker compose -f docker-compose.test.yml down
sudo rm -f test-data/pcmonitor.db* test-data/secret_key
docker compose -f docker-compose.test.yml up -d --build
```

**Laptop:**

1. If the agent is installed, remove it ([section 4](#remove)) and check `C:\ProgramData\PCMonitor` has gone.
   Press **Unpair** in the test hub's Settings.
2. Remove any accounts a test created, such as a **Parent** account (**Settings → Accounts → Other users**). Never
   remove `Admin`.
3. Put `Child` back to standard or administrator with the commands under [Accounts](#accounts). If the account
   is in a bad state, delete it in Settings and create it again.
4. If it's still not right, run `rstrui.exe` and go back to a restore point. A restore point covers Windows and
   installed programs, not personal files. Check `ssh test-pc-pro hostname` (or `test-pc-home`) afterwards.

If Windows is reinstalled, the laptop gets a new host key. Remove the old one on the development PC with
`ssh-keygen -R <laptop IP>`, repeat the `ssh-keyscan` step on the Docker machine, and add both keys again.
