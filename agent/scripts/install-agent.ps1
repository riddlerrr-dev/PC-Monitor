<#
.SYNOPSIS
    Installs the PC Monitor agent service. TEST LAPTOP ONLY: never on the development PC or the real child's PC.

.DESCRIPTION
    Run as an administrator, in Windows PowerShell 5.1 or PowerShell 7:
        powershell -ExecutionPolicy Bypass -File install-agent.ps1 -BuildFolder <folder> -Sha256 <build hash>

    Before changing anything it runs verify-build.ps1, which checks that the build and these scripts are in folders
    only administrators can change, and that every file matches the build hash from the CI run's summary.

    Then it copies the build to C:\Program Files\PC Monitor\Agent, registers the event-log source and the service
    (quoted path, automatic start, LocalSystem, restart on failure), locks down who may control the service, registers
    it to start in Safe Mode, and starts it. The service then locks down its data folder, C:\ProgramData\PCMonitor,
    which this script checks. Pair it afterwards with pair.ps1. See docs/testing.md and docs/decisions/0001 and 0003.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $BuildFolder,
    [Parameter(Mandatory)] [string] $Sha256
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
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    throw "$ServiceName is already installed. Run uninstall-agent.ps1 first."
}

$BuildFolder = (Resolve-Path -LiteralPath $BuildFolder).Path.TrimEnd('\')
$exeSha256 = & (Join-Path $PSScriptRoot 'verify-build.ps1') -BuildFolder $BuildFolder -Sha256 $Sha256

# --- Install ---

if (Test-Path -LiteralPath $InstallDir) { Remove-Item -LiteralPath $InstallDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item -Path (Join-Path $BuildFolder '*') -Destination $InstallDir -Recurse
if ((Get-Sha256 $ExePath) -ne $exeSha256) { throw 'The copied exe has the wrong SHA-256' }

New-Item -Path $EventSourceKey -Force | Out-Null
New-ItemProperty -Path $EventSourceKey -Name EventMessageFile -PropertyType ExpandString -Value $EventMessageFile -Force | Out-Null

# The quote marks are part of the stored path, so it isn't an unquoted service path.
New-Service -Name $ServiceName -BinaryPathName "`"$ExePath`"" -DisplayName 'PC Monitor agent (test)' `
    -Description 'Checks in with the PC Monitor hub and keeps a copy of the allowed hours (test build, issue #16).' `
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

# The service locks down its data folder as it starts. Check it did: owner Administrators, inheritance off, and only
# SYSTEM and Administrators have access.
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
    $problem = $null
    break
}
if ($problem) {
    Write-Warning "The data folder $DataDir isn't locked down ($problem). Check the event log (docs/testing.md)."
}

Write-Host ''
& sc.exe qc $ServiceName
& sc.exe qfailure $ServiceName
Write-Host "Service permissions: $sd"
foreach ($key in $SafeBootKeys) { Write-Host "$key = $((Get-Item -Path $key).GetValue(''))" }
Get-Service -Name $ServiceName | Format-Table -AutoSize Name, Status, StartType
if (-not $problem) { Write-Host "Data folder locked down: $DataDir"; & icacls.exe $DataDir }
Write-Host 'Next: pair it with pair.ps1 -Hub <address> -Port <agent port> -Code <code from Settings > Paired PC>.'
