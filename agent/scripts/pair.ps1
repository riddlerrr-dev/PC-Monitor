<#
.SYNOPSIS
    Pairs the PC Monitor agent with a hub, or changes only the hub's address. Administrators only. TEST LAPTOP ONLY
    until the installer (#19) takes this over.

.DESCRIPTION
    Run as an administrator, in Windows PowerShell 5.1 or PowerShell 7:

        powershell -ExecutionPolicy Bypass -File pair.ps1 -Hub <address> -Port <agent port> -Code <6 digits>
        powershell -ExecutionPolicy Bypass -File pair.ps1 -Hub <new address> -Port <agent port> -ChangeAddress

    The code comes from the hub's Settings > Paired PC. -Hub is the hub's IP address or name, without https://.
    -Port is the hub's agent port: 8443 unless it was changed (the test hub uses 8444).

    It writes a request into the agent's data folder, which only administrators and the service can use, so a standard
    user has no way to start pairing. The agent reads and deletes it within a few seconds, does it, and writes back
    the result, which this script prints. The code is never logged. The request's owner is set to Administrators, as
    the agent reads only files owned by SYSTEM or Administrators. See docs/decisions/0003-agent-local-state.md and
    0004-agent-enforcement.md.

    -ChangeAddress is for when the hub's address has changed. It needs no new pairing, because the hub is identified
    by its key, not its address: the agent saves the new address only if the hub there has the key it paired with.
#>
[CmdletBinding(DefaultParameterSetName = 'Pair')]
param(
    [Parameter(Mandatory)] [string] $Hub,
    [ValidateRange(1, 65535)] [int] $Port = 8443,
    [Parameter(Mandatory, ParameterSetName = 'Pair')] [ValidatePattern('^\d{6}$')] [string] $Code,
    [Parameter(Mandatory, ParameterSetName = 'Address')] [switch] $ChangeAddress,
    [ValidateRange(10, 600)] [int] $TimeoutSeconds = 60
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$ServiceName = 'PCMonitorAgent'
$DataDir = Join-Path $env:ProgramData 'PCMonitor'
$RequestFile = Join-Path $DataDir 'pair-request.json'
$ResultFile = Join-Path $DataDir 'pair-result.json'
$Trusted = @('S-1-5-18', 'S-1-5-32-544') # SYSTEM, Administrators

function Get-Sid([System.Security.Principal.IdentityReference] $Identity) {
    try { $Identity.Translate([System.Security.Principal.SecurityIdentifier]).Value } catch { $Identity.Value }
}

$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
if (-not ([System.Security.Principal.WindowsPrincipal] $identity).IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this as an administrator.'
}

if ($Hub -match '://') { throw "Give the hub's address without https://, for example -Hub 192.168.1.20 -Port 8443." }
if (@('Dns', 'IPv4', 'IPv6') -notcontains [string][System.Uri]::CheckHostName($Hub)) { throw "'$Hub' isn't an IP address or name." }

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $service -or $service.Status -ne 'Running') {
    throw 'The PC Monitor agent service isn''t running. Install it with install-agent.ps1 first.'
}

# Only write the code into the folder once the agent has locked it down, so nobody else can read it.
$item = Get-Item -LiteralPath $DataDir -Force -ErrorAction SilentlyContinue
if (-not $item -or ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
    throw "$DataDir doesn't exist or isn't a real folder. Check the agent's event log (docs/testing.md)."
}
$acl = Get-Acl -LiteralPath $DataDir
$owner = Get-Sid ([System.Security.Principal.NTAccount] $acl.Owner)
$open = @($acl.Access | Where-Object { $Trusted -notcontains (Get-Sid $_.IdentityReference) })
if ($owner -ne 'S-1-5-32-544' -or -not $acl.AreAccessRulesProtected -or $open) {
    throw "$DataDir isn't locked down yet, so the request wasn't written. Check the agent's event log (docs/testing.md)."
}

$id = [guid]::NewGuid().ToString()
$request = [ordered]@{ id = $id; action = 'pair'; host = $Hub; port = $Port }
if ($ChangeAddress) { $request.action = 'address' } else { $request.code = $Code }

if (Test-Path -LiteralPath $ResultFile) { Remove-Item -LiteralPath $ResultFile -Force }
# Written whole to a temporary file, then moved into place, so the agent never reads half a request.
$temp = Join-Path $DataDir "pair-request.$id.tmp"
[System.IO.File]::WriteAllText($temp, ($request | ConvertTo-Json -Compress), (New-Object System.Text.UTF8Encoding $false))
# The agent only reads files owned by SYSTEM or Administrators. An elevated administrator's files usually are owned by
# Administrators already, but that is a Windows setting, so it is set here.
try {
    $fileAcl = Get-Acl -LiteralPath $temp
    $fileAcl.SetOwner([System.Security.Principal.SecurityIdentifier] 'S-1-5-32-544')
    Set-Acl -LiteralPath $temp -AclObject $fileAcl
    if ((Get-Sid ([System.Security.Principal.NTAccount] (Get-Acl -LiteralPath $temp).Owner)) -ne 'S-1-5-32-544') {
        throw 'the owner is still someone else'
    }
} catch {
    Remove-Item -LiteralPath $temp -Force
    throw "Couldn't make Administrators the request's owner ($_), so it wasn't sent."
}
Move-Item -LiteralPath $temp -Destination $RequestFile -Force
$request = $null

$what = if ($ChangeAddress) { "change the hub's address to ${Hub}:$Port" } else { "pair with the hub at ${Hub}:$Port" }
Write-Host "Asked the agent to $what. Waiting for it..."

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 500
    if (-not (Test-Path -LiteralPath $ResultFile)) { continue }
    try { $result = Get-Content -LiteralPath $ResultFile -Raw -Encoding UTF8 | ConvertFrom-Json } catch { continue }
    if ($result.id -ne $id -and $result.id -ne '') { continue }
    Remove-Item -LiteralPath $ResultFile -Force
    if ($result.ok) {
        Write-Host $result.message -ForegroundColor Green
        if ($result.fingerprint) { Write-Host "Hub key: $($result.fingerprint)" }
        exit 0
    }
    Write-Host $result.message -ForegroundColor Red
    exit 1
}

# Don't leave the code on disk if the agent never picked it up.
if (Test-Path -LiteralPath $RequestFile) { Remove-Item -LiteralPath $RequestFile -Force }
throw "The agent didn't answer within $TimeoutSeconds seconds. Check that the service is running and look at its event log (docs/testing.md)."
