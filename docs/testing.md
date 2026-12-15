# Testing on the test laptop

Anything that runs on Windows is tested on a spare laptop, controlled by its own **test hub**. Never use the
everyday development PC, the real hub or the real child's PC.

| Part | What it is |
|---|---|
| Development PC | Where code is written and built. Reaches the laptop with `ssh test-pc`. Nothing of PC Monitor is installed on it |
| Test laptop | A spare Windows 11 laptop named `pc-monitor-test`, with an `Admin` account and a throwaway `Child` account |
| Test hub | A second PC Monitor in Docker on the Docker machine, on port **8081** (dashboard) and **8444** (agent API, HTTPS), managing only the test laptop |

## Safety rules

- `Child` is the only account that may be demoted, locked out or graduated.
- Make a restore point before the first install of each new build.
- The test hub's settings contain only the test laptop's address, and it has its own SSH key and ntfy topic.
- Don't keep anything on the laptop that you'd mind losing.

## 1. Set up the laptop

Windows 11 **Home** is best if you have the choice, because messages and warnings have to work without the Pro
features.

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

### Accounts

Name the laptop `pc-monitor-test` (**Settings → System → About → Rename this PC**). Sign in with a **local**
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

### OpenSSH Server

In PowerShell as administrator:

```powershell
Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0
Set-Service sshd -StartupType Automatic
Start-Service sshd
```

### Keys

Two machines log in to the laptop, each with its own key: the development PC and the test hub.

**On the development PC** (press Enter twice for no passphrase, so tools can use the key unattended):

```powershell
ssh-keygen -t ed25519 -f $HOME\.ssh\pc_monitor_test -C pc-monitor-test-dev
Get-Content $HOME\.ssh\pc_monitor_test.pub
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

**On the laptop**, in PowerShell as administrator, add both printed lines. `Admin` is an administrator, so
Windows reads its keys from this file only:

```powershell
$keys = "$env:ProgramData\ssh\administrators_authorized_keys"
Add-Content -Encoding ascii -Path $keys -Value 'ssh-ed25519 AAAA...development PC... pc-monitor-test-dev'
Add-Content -Encoding ascii -Path $keys -Value 'ssh-ed25519 AAAA...test hub... pc-monitor-test-hub'
icacls.exe $keys /inheritance:r /grant "*S-1-5-32-544:F" /grant "*S-1-5-18:F"
```

### `ssh test-pc` from the development PC

Add this to `C:\Users\<you>\.ssh\config` (a file named just `config`, not `config.txt`), using the laptop's
address. Both `ssh test-pc` and `ssh pc-monitor-test` then work:

```
Host test-pc pc-monitor-test
    HostName 192.168.1.60
    User Admin
    IdentityFile ~/.ssh/pc_monitor_test
    IdentitiesOnly yes
```

On the laptop, show its host key fingerprint:

```powershell
ssh-keygen -lf C:\ProgramData\ssh\ssh_host_ed25519_key.pub
```

Then connect from the development PC. Type `yes` only if the `SHA256:...` fingerprint it shows is the same:

```powershell
ssh test-pc whoami
```

It should print `pc-monitor-test\admin` without asking for a password. If it asks for a password, run
`ssh -v test-pc whoami`: it should say `Offering public key: ...pc_monitor_test`. If it tries only the default key
names (`id_rsa`, `id_ed25519` and so on), the `config` entry isn't being used.

Once that works, turn password logins off. On the laptop, open `C:\ProgramData\ssh\sshd_config` in Notepad as
administrator, add `PasswordAuthentication no` as the **first line**, save, and run `Restart-Service sshd`. Check
`ssh test-pc whoami` still works.

### Restore point

On the laptop, search for **Create a restore point**, choose drive C:, press **Configure** and turn protection on,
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

**First time only**, on the laptop in PowerShell as administrator (over `ssh test-pc`, type `powershell` first):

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
gh run download $run -n agent-hello -D "$env:TEMP\agent-hello-$run"
scp -r "$env:TEMP\agent-hello-$run" test-pc:C:/ProgramData/PCMonitorBuilds/
Remove-Item -Recurse "$env:TEMP\agent-hello-$run"
```

The run's summary on GitHub has a table with each build's **build hash** (the SHA-256 of its `SHA256SUMS` file,
which lists every file in the build). Copy it from GitHub, not from the laptop. On the laptop, `Get-FileHash` of
that `SHA256SUMS` must give the same value, and the install script checks it again, along with every file.

Ask for a restore point before installing a new build for the first time. Installs and checks are run over
`ssh test-pc`. Anything that appears on screen, such as a warning or a message, has to be watched on the laptop
while signed in as `Child`.

The hub can really shut the laptop down, which ends any SSH session. Be ready to switch it on again by hand.

## 4. Hello-world agent service (issue #14)

The skeleton the agent is built on: a service that starts with Windows, also in Safe Mode, and shows each person
who signs in one message, "The PC Monitor test service is running". It has no network code or settings. It logs to
the Windows **Application** event log, source `PCMonitorAgent`. Remove it when the tests are done.

In PowerShell as administrator on the laptop, in the build's folder:

```powershell
cd C:\ProgramData\PCMonitorBuilds\agent-hello-<run id>
(Get-FileHash .\aot\SHA256SUMS).Hash                   # must match the "aot" build hash on GitHub
powershell -ExecutionPolicy Bypass -File .\install-hello.ps1 -BuildFolder .\aot -Sha256 <aot build hash from GitHub>
```

The script refuses to install if any file doesn't match, or if the build or the scripts are in a folder that
anyone other than an administrator can change. It ends by showing `sc qc` (the path must start with `"`), the
restart-on-failure settings and the two Safe Mode keys.

Reading the event log:

```powershell
Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'PCMonitorAgent' } -MaxEvents 10 |
    Format-List TimeCreated, Message
```

### Checks

1. **Starts on boot.** Run `shutdown.exe /r /t 5`, which gives SSH time to return. Use a restart, not Shut down: with Fast Startup on, Shut down
   hibernates services instead of stopping them. Afterwards, compare `(Get-CimInstance Win32_OperatingSystem).LastBootUpTime`
   with the "test service started" event. It should be within a minute or so.
2. **Message to `Child`.** At the laptop, sign in as `Child` (a standard user). A "PC Monitor (test)" box appears
   within about 5 seconds. The log says "Message shown to Child".
3. **Fast user switching.** Signed in as `Admin` at the laptop, choose **Switch user** and sign in as `Child`: the
   message appears for `Child`. Switch back to `Admin`: no second message, because each sign-in gets one.
4. **Restarts if killed.** `Stop-Process -Name PCMonitor.Agent -Force`, wait 10 seconds, then
   `Get-Service PCMonitorAgent` shows **Running**.
5. **Memory.** After 5 minutes idle:
   `Get-Process PCMonitor.Agent | Select-Object WorkingSet64, PrivateMemorySize64`. CI builds only Native AOT. To compare
   publish modes again, remove `-Modes aot` from the publish step in `ci.yml` on a branch. Then, for each mode's
   folder (`.\self-contained`, `.\single-file`, `.\single-file-trimmed`), uninstall and install it with that mode's
   build hash. The framework-dependent build needs a .NET runtime, which the laptop doesn't have, so it isn't
   installed.
6. **Antivirus.**

   ```powershell
   Get-MpComputerStatus | Select-Object AMServiceEnabled, RealTimeProtectionEnabled, AntivirusSignatureLastUpdated
   Get-MpThreatDetection                              # nothing about PCMonitor
   Start-MpScan -ScanType CustomScan -ScanPath C:\ProgramData\PCMonitorBuilds
   Get-ItemProperty HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy -Name VerifiedAndReputablePolicyState  # Smart App Control: 0 off, 1 on, 2 evaluation
   ```

   For SmartScreen, give a copy the "downloaded from the internet" mark. Then, at the laptop, double-click it in
   Explorer and note what appears. If Windows lets it run, a console window flashes up and closes: it won't run
   outside the service.

   ```powershell
   $copy = "$env:USERPROFILE\Desktop\smartscreen-test.exe"
   Copy-Item .\aot\PCMonitor.Agent.exe $copy
   Set-Content -Path $copy -Stream Zone.Identifier -Value "[ZoneTransfer]`r`nZoneId=3"
   # after the test:
   Remove-Item $copy
   ```

7. **Refuses an unsafe build folder.** Make `Child` the owner of one file in a scratch copy of the build:
   `Copy-Item .\aot .\aot-check -Recurse`, then `icacls.exe .\aot-check\SHA256SUMS /setowner Child`. Then
   `powershell -ExecutionPolicy Bypass -File .\verify-build.ps1 -BuildFolder .\aot-check -Sha256 <aot build hash>`
   must fail with "owned by …\Child". Afterwards, `Remove-Item -Recurse .\aot-check`.
8. **Safe Mode.** This uses a one-time Safe Mode boot entry, so the restart afterwards goes back to normal by
   itself and nothing has to be run in Safe Mode. Over `ssh test-pc`, in PowerShell as administrator:

   ```powershell
   $out = bcdedit.exe /copy "{current}" /d "PC Monitor Safe Mode test" | Out-String
   $entry = [regex]::Match($out, '\{[0-9a-fA-F-]{36}\}').Value
   bcdedit.exe /set $entry safeboot minimal               # later: safeboot network, for Safe Mode with Networking
   bcdedit.exe /bootsequence $entry                       # use it for the next start only
   shutdown.exe /r /t 5
   ```

   SSH doesn't work in Safe Mode, so the rest is at the laptop. Sign in as `Child`; a PIN doesn't work in Safe Mode,
   so use the password if it has one. The message should appear. Both modes say "Safe Mode" in the corners; to tell
   them apart, run `reg query HKLM\SYSTEM\CurrentControlSet\Control\SafeBoot\Option /v OptionValue` in a Command
   Prompt (`0x1` = Safe Mode, `0x2` = with Networking). Restart from the Start menu to go back to normal.

   Repeat with `safeboot network` (the same `$entry`, `bcdedit.exe /set $entry safeboot network` and
   `/bootsequence` again). Afterwards, over SSH, check the event log and delete the entry with
   `bcdedit.exe /delete $entry`.

### Remove

```powershell
powershell -ExecutionPolicy Bypass -File .\uninstall-hello.ps1
cd \; Remove-Item -Recurse C:\ProgramData\PCMonitorBuilds\agent-hello-<run id>
```

The uninstall script stops and deletes the service, removes the Safe Mode keys, the event-log source and
`C:\Program Files\PC Monitor`, and checks that none of them is left.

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

1. If the hello-world service is installed, remove it ([section 4](#remove)). Once there is a real agent
   (issue #16 onwards): uninstall it, and check `C:\ProgramData\PCMonitor` has gone.
2. Remove any accounts a test created, such as a **Parent** account (**Settings → Accounts → Other users**). Never
   remove `Admin`.
3. Put `Child` back to standard or administrator with the commands under [Accounts](#accounts). If the account
   is in a bad state, delete it in Settings and create it again.
4. If it's still not right, run `rstrui.exe` and go back to a restore point. A restore point covers Windows and
   installed programs, not personal files. Check `ssh test-pc whoami` afterwards.

If Windows is reinstalled, the laptop gets a new host key. Remove the old one on the development PC with
`ssh-keygen -R <laptop IP>`, repeat the `ssh-keyscan` step on the Docker machine, and add both keys again.
