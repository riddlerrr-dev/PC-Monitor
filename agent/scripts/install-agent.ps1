<#
.SYNOPSIS
    Installs or upgrades the PC Monitor agent service. TEST LAPTOP ONLY: never on the development PC or the real
    child's PC.

.DESCRIPTION
    Run as an administrator, in Windows PowerShell 5.1 or PowerShell 7:
        powershell -ExecutionPolicy Bypass -File install-agent.ps1 -BuildFolder <folder> -Sha256 <build hash>

    Before changing anything it runs verify-build.ps1, which checks that the build and these scripts are in folders
    only administrators can change, and that every file matches the build hash from the CI run's summary.

    Then it copies the build to C:\Program Files\PC Monitor\Agent, registers the event-log source and the service
    (quoted path, automatic start, LocalSystem, restart on failure), locks down who may control the service, registers
    it to start in Safe Mode, and starts it. The service then locks down its data folder, C:\ProgramData\PCMonitor,
    which this script checks. Pair it afterwards with pair.ps1. See docs/testing.md and docs/decisions/0001 and 0003.

    With -Upgrade it replaces an installed agent with a new build instead:
        powershell -ExecutionPolicy Bypass -File install-agent.ps1 -BuildFolder <folder> -Sha256 <build hash> -Upgrade
    It runs the same checks, stops the service (which saves its trusted time as it stops), replaces the program files,
    checks the exe's hash again and starts it. The data folder (pairing, plan, events), the service's permissions and the
    Safe Mode keys are kept, and checked afterwards. As Windows has been up for a while, the agent logs that it
    restarted rather than reporting the PC as switched on.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $BuildFolder,
    [Parameter(Mandatory)] [string] $Sha256,
    [switch] $Upgrade
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$ServiceName = 'PCMonitorAgent'
$InstallDir = Join-Path $env:ProgramFiles 'PC Monitor\Agent'
$ExePath = Join-Path $InstallDir 'PCMonitor.Agent.exe'
$DataDir = Join-Path $env:ProgramData 'PCMonitor'
$SafeBootKeys = @(
    "HKLM:\SYSTEM\CurrentControlSet\Control\SafeBoot\Minimal\$ServiceName"
    "HKLM:\SYSTEM\CurrentControlSet\Control\SafeBoot\Network\$ServiceName"
)
$EventSourceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\$ServiceName"
# .NET Framework 4.8 is part of Windows 10 and 11; its message file shows the agent's event-log text as it is.
$EventMessageFile = '%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\EventLogMessages.dll'

# Who may do what to the service (docs/decisions/0003-agent-local-state.md). SYSTEM and Administrators keep the rights
# Windows gives them by default; everyone else who is signed in (AU, which includes interactive users) may only query
# its configuration and status (CC, LC) and read its permissions (RC): not start, stop, pause, reconfigure or delete it.
$ServiceDacl = 'D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCRC;;;AU)'

$SystemSid = 'S-1-5-18'
$AdminsSid = 'S-1-5-32-544'
$Description = 'Enforces the allowed hours from the PC Monitor hub, online and offline (test build, issue #17).'

function Get-Sha256([string] $Path) {
    (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

function Get-Sid([System.Security.Principal.IdentityReference] $Identity) {
    try { $Identity.Translate([System.Security.Principal.SecurityIdentifier]).Value } catch { $Identity.Value }
}

# --- Checks; nothing has been changed yet ---

$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
if (-not ([System.Security.Principal.WindowsPrincipal] $identity).IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this as an administrator.'
}
$installed = [bool] (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)
if ($installed -and -not $Upgrade) {
    throw "$ServiceName is already installed. Use -Upgrade to replace the build, or run uninstall-agent.ps1 first."
}
if ($Upgrade -and -not $installed) {
    throw "$ServiceName isn't installed, so there is nothing to upgrade. Install it without -Upgrade."
}

$BuildFolder = (Resolve-Path -LiteralPath $BuildFolder).Path.TrimEnd('\')
$exeSha256 = & (Join-Path $PSScriptRoot 'verify-build.ps1') -BuildFolder $BuildFolder -Sha256 $Sha256

# The service locks down its data folder as it starts. Checks it did: owner Administrators, inheritance off, and only
# SYSTEM and Administrators have access. Returns the problem, or $null.
function Test-DataFolder {
    $problem = 'it was not created'
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Seconds 1
        $item = Get-Item -LiteralPath $DataDir -Force -ErrorAction SilentlyContinue
        if (-not $item) { continue }
        if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) { $problem = 'it is a link'; continue }
        $acl = Get-Acl -LiteralPath $DataDir
        $owner = Get-Sid ([System.Security.Principal.NTAccount] $acl.Owner)
        $others = @($acl.Access | Where-Object { @($SystemSid, $AdminsSid) -notcontains (Get-Sid $_.IdentityReference) })
        if ($owner -ne $AdminsSid) { $problem = "its owner is $($acl.Owner)"; continue }
        if (-not $acl.AreAccessRulesProtected) { $problem = 'it inherits permissions'; continue }
        if ($others) { $problem = "$($others[0].IdentityReference) has access"; continue }
        return $null
    }
    return $problem
}

function Show-Summary([string] $Problem) {
    Write-Host ''
    & sc.exe qc $ServiceName
    & sc.exe qfailure $ServiceName
    Write-Host "Service permissions: $(((& sc.exe sdshow $ServiceName) -join '').Trim())"
    foreach ($key in $SafeBootKeys) { Write-Host "$key = $((Get-Item -Path $key).GetValue(''))" }
    Get-Service -Name $ServiceName | Format-Table -AutoSize Name, Status, StartType
    if ($Problem) {
        Write-Warning "The data folder $DataDir isn't locked down ($Problem). Check the event log (docs/testing.md)."
    } else {
        Write-Host "Data folder locked down: $DataDir"
        & icacls.exe $DataDir
    }
}

# --- Upgrade ---

if ($Upgrade) {
    $service = Get-Service -Name $ServiceName
    if ($service.Status -ne 'Stopped') {
        Stop-Service -Name $ServiceName
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
    }
    # The files stay locked until the process has really gone.
    for ($i = 0; $i -lt 30 -and (Get-Process -Name 'PCMonitor.Agent' -ErrorAction SilentlyContinue); $i++) {
        Start-Sleep -Seconds 1
    }
    if (Get-Process -Name 'PCMonitor.Agent' -ErrorAction SilentlyContinue) { throw 'The agent is still running after the service stopped.' }

    Get-ChildItem -LiteralPath $InstallDir -Force | Remove-Item -Recurse -Force
    Copy-Item -Path (Join-Path $BuildFolder '*') -Destination $InstallDir -Recurse
    if ((Get-Sha256 $ExePath) -ne $exeSha256) { throw 'The copied exe has the wrong SHA-256. The service was left stopped.' }
    Set-Service -Name $ServiceName -Description $Description

    # Nothing else is changed: check it all survived.
    $dacl = (((& sc.exe sdshow $ServiceName) -join '').Trim() -split 'S:')[0]
    if ($dacl -ne $ServiceDacl) { throw "The service's permissions changed: expected $ServiceDacl, got $dacl" }
    foreach ($key in $SafeBootKeys) { if (-not (Test-Path -Path $key)) { throw "The Safe Mode key $key is missing" } }

    Start-Service -Name $ServiceName
    (Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
    Show-Summary (Test-DataFolder)
    Write-Host "Upgraded. The saved pairing and plan were kept; the agent's log is in $DataDir\logs."
    return
}

# --- Install ---

if (Test-Path -LiteralPath $InstallDir) { Remove-Item -LiteralPath $InstallDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item -Path (Join-Path $BuildFolder '*') -Destination $InstallDir -Recurse
if ((Get-Sha256 $ExePath) -ne $exeSha256) { throw 'The copied exe has the wrong SHA-256' }

New-Item -Path $EventSourceKey -Force | Out-Null
New-ItemProperty -Path $EventSourceKey -Name EventMessageFile -PropertyType ExpandString -Value $EventMessageFile -Force | Out-Null

# The quote marks are part of the stored path, so it isn't an unquoted service path.
New-Service -Name $ServiceName -BinaryPathName "`"$ExePath`"" -DisplayName 'PC Monitor agent (test)' `
    -Description $Description `
    -StartupType Automatic | Out-Null

$qc = & sc.exe qc $ServiceName
$pathLine = $qc | Where-Object { $_ -match 'BINARY_PATH_NAME' }
if (-not ($pathLine -match 'BINARY_PATH_NAME\s*:\s*"')) {
    & sc.exe delete $ServiceName | Out-Null
    throw "The service path isn't quoted: $pathLine"
}

& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/restart/5000 | Out-Null
if ($LASTEXITCODE -ne 0) { throw "sc failure exited with $LASTEXITCODE" }
& sc.exe failureflag $ServiceName 1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw "sc failureflag exited with $LASTEXITCODE" }

# Lock down who may control the service, then check it took: Windows' defaults aren't relied on.
& sc.exe sdset $ServiceName $ServiceDacl | Out-Null
if ($LASTEXITCODE -ne 0) { throw "sc sdset exited with $LASTEXITCODE" }
$sd = ((& sc.exe sdshow $ServiceName) -join '').Trim()
$dacl = ($sd -split 'S:')[0]
if ($dacl -ne $ServiceDacl) {
    & sc.exe delete $ServiceName | Out-Null
    throw "The service's permissions aren't what was set. Expected $ServiceDacl, got $dacl"
}

foreach ($key in $SafeBootKeys) { New-Item -Path $key -Value 'Service' -Force | Out-Null }

Start-Service -Name $ServiceName
Show-Summary (Test-DataFolder)
Write-Host 'Next: pair it with pair.ps1 -Hub <address> -Port <agent port> -Code <code from Settings > Paired PC>.'
