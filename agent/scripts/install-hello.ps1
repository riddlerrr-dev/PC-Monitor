<#
.SYNOPSIS
    Installs the hello-world PC Monitor agent service. TEST LAPTOP ONLY: never on the development PC or the real
    child's PC.

.DESCRIPTION
    Run as an administrator, in Windows PowerShell 5.1 or PowerShell 7:
        powershell -ExecutionPolicy Bypass -File install-hello.ps1 -BuildFolder <folder> -Sha256 <build hash>

    Before changing anything it runs verify-build.ps1, which checks that the build and these scripts are in folders
    only administrators can change, and that every file matches the build hash from the CI run's summary.

    Then it copies the build to C:\Program Files\PC Monitor\Agent, registers the event-log source and the service
    (quoted path, automatic start, LocalSystem, restart on failure), registers it to start in Safe Mode, and
    starts it. See docs/testing.md and docs/decisions/0001-windows-agent.md.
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
$SafeBootKeys = @(
    "HKLM:\SYSTEM\CurrentControlSet\Control\SafeBoot\Minimal\$ServiceName"
    "HKLM:\SYSTEM\CurrentControlSet\Control\SafeBoot\Network\$ServiceName"
)
$EventSourceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\$ServiceName"
# .NET Framework 4.8 is part of Windows 10 and 11; its message file shows the agent's event-log text as it is.
$EventMessageFile = '%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\EventLogMessages.dll'

function Get-Sha256([string] $Path) {
    (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

# --- Checks; nothing has been changed yet ---

$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
if (-not ([System.Security.Principal.WindowsPrincipal] $identity).IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this as an administrator.'
}
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    throw "$ServiceName is already installed. Run uninstall-hello.ps1 first."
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
    -Description 'Hello-world test build of the PC Monitor agent (issue #14).' -StartupType Automatic | Out-Null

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

foreach ($key in $SafeBootKeys) { New-Item -Path $key -Value 'Service' -Force | Out-Null }

Start-Service -Name $ServiceName

Write-Host ''
& sc.exe qc $ServiceName
& sc.exe qfailure $ServiceName
foreach ($key in $SafeBootKeys) { Write-Host "$key = $((Get-Item -Path $key).GetValue(''))" }
Get-Service -Name $ServiceName | Format-Table -AutoSize Name, Status, StartType
