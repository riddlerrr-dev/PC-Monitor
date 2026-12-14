# Testing on the test laptop

Anything that runs on Windows is tested on a spare laptop, controlled by its own **test hub**. Never use the
everyday development PC, the real hub or the real child's PC.

| Part | What it is |
|---|---|
| Development PC | Where code is written and built. Reaches the laptop with `ssh test-pc`. Nothing of PC Monitor is installed on it |
| Test laptop | A spare Windows 11 laptop named `pc-monitor-test`, with an `Admin` account and a throwaway `Child` account |
| Test hub | A second PC Monitor in Docker on the Docker machine, on port **8081**, managing only the test laptop |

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

## 3. Copy builds to the laptop

From the development PC:

```powershell
ssh test-pc "mkdir C:\PCMonitorBuilds"                  # first time only
scp -r <build folder> test-pc:C:/PCMonitorBuilds/
```

Ask for a restore point before installing a new build for the first time. Installs and checks are run over
`ssh test-pc`. Anything that appears on screen, such as a warning or a message, has to be watched on the laptop
while signed in as `Child`.

The hub can really shut the laptop down, which ends any SSH session. Be ready to switch it on again by hand.

## 4. Reset

Reset only what the last test changed.

**Test hub** (on the Docker machine). This erases its history, accounts and settings, but keeps its SSH key and the
laptop's host key:

```bash
docker compose -f docker-compose.test.yml down
sudo rm -f test-data/pcmonitor.db* test-data/secret_key
docker compose -f docker-compose.test.yml up -d --build
```

**Laptop:**

1. Once there is an agent to install (issue #16 onwards): uninstall it, and check `C:\ProgramData\PCMonitor` has
   gone.
2. Remove any accounts a test created, such as a **Parent** account (**Settings → Accounts → Other users**). Never
   remove `Admin`.
3. Put `Child` back to standard or administrator with the commands under [Accounts](#accounts). If the account
   is in a bad state, delete it in Settings and create it again.
4. If it's still not right, run `rstrui.exe` and go back to a restore point. A restore point covers Windows and
   installed programs, not personal files. Check `ssh test-pc whoami` afterwards.

If Windows is reinstalled, the laptop gets a new host key. Remove the old one on the development PC with
`ssh-keygen -R <laptop IP>`, repeat the `ssh-keyscan` step on the Docker machine, and add both keys again.
