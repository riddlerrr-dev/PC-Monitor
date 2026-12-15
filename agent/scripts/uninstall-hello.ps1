<#
.SYNOPSIS
    Removes the hello-world PC Monitor agent service and everything install-hello.ps1 added. TEST LAPTOP ONLY.

.DESCRIPTION
    Run as an administrator:
        powershell -ExecutionPolicy Bypass -File uninstall-hello.ps1
    Safe to run more than once. Ends by checking that nothing is left behind.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$ServiceName = 'PCMonitorAgent'
$ProductDir = Join-Path $env:ProgramFiles 'PC Monitor'
$InstallDir = Join-Path $ProductDir 'Agent'
$Keys = @(
    "HKLM:\SYSTEM\CurrentControlSet\Control\SafeBoot\Minimal\$ServiceName"
    "HKLM:\SYSTEM\CurrentControlSet\Control\SafeBoot\Network\$ServiceName"
    "HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\$ServiceName"
)

$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
if (-not ([System.Security.Principal.WindowsPrincipal] $identity).IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this as an administrator.'
}

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($service) {
    # A normal stop doesn't count as a failure, so the restart-on-failure actions don't bring it back.
    if ($service.Status -ne 'Stopped') {
        Stop-Service -Name $ServiceName -Force
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
    & sc.exe delete $ServiceName | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc delete exited with $LASTEXITCODE" }
    for ($i = 0; $i -lt 30 -and (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue); $i++) {
        Start-Sleep -Seconds 1
    }
}

foreach ($key in $Keys) {
    if (Test-Path -Path $key) { Remove-Item -Path $key -Recurse -Force }
}
if (Test-Path -LiteralPath $InstallDir) { Remove-Item -LiteralPath $InstallDir -Recurse -Force }
if ((Test-Path -LiteralPath $ProductDir) -and -not (Get-ChildItem -LiteralPath $ProductDir -Force)) {
    Remove-Item -LiteralPath $ProductDir -Force
}

$left = @()
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) { $left += "service $ServiceName" }
$left += $Keys | Where-Object { Test-Path -Path $_ }
if (Test-Path -LiteralPath $InstallDir) { $left += $InstallDir }
if ($left) { throw "Still there: $($left -join ', ')" }
Write-Host 'Removed: no service, Safe Mode keys, event-log source or program folder left.'
