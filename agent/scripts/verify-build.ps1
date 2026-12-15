<#
.SYNOPSIS
    Checks an agent build before it is installed. Changes nothing.

.DESCRIPTION
    Throws, naming the problem, unless:
      * the build folder, every file in it, and the folder these scripts are in can be changed only by the
        Administrators group or its members, SYSTEM or TrustedInstaller, and are owned by one of them;
      * the folder's SHA256SUMS has the SHA-256 given (the "build hash" from the CI run's summary);
      * every file in the folder is listed in SHA256SUMS with the right hash, nothing is missing and nothing is extra.
    On success, returns the expected SHA-256 of PCMonitor.Agent.exe. install-hello.ps1 runs it first.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File verify-build.ps1 -BuildFolder <folder> -Sha256 <build hash>
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $BuildFolder,
    [Parameter(Mandatory)] [string] $Sha256
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$AdminSids = @(
    'S-1-5-18'      # SYSTEM
    'S-1-5-32-544'  # Administrators
    'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'  # TrustedInstaller
)
# Files an administrator copies in (for example with scp) are owned by that user, not by the Administrators group,
# so current members of Administrators are trusted too. A standard user such as Child never is.
try {
    $AdminSids += @(Get-LocalGroupMember -SID 'S-1-5-32-544' | ForEach-Object { $_.SID.Value })
}
catch {
    Write-Warning "Couldn't list the Administrators group ($_); only the group itself, SYSTEM and TrustedInstaller are trusted."
}

function Get-Sha256([string] $Path) {
    (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

function Get-Sid([System.Security.Principal.IdentityReference] $Identity) {
    try { $Identity.Translate([System.Security.Principal.SecurityIdentifier]).Value } catch { $Identity.Value }
}

function Assert-AdminOnly([string] $Path) {
    $acl = Get-Acl -LiteralPath $Path
    $owner = Get-Sid ([System.Security.Principal.NTAccount] $acl.Owner)
    if ($AdminSids -notcontains $owner) { throw "$Path is owned by $($acl.Owner), not by an administrator or SYSTEM" }
    # Write, Delete, DeleteSubdirectoriesAndFiles, ChangePermissions and TakeOwnership, plus GENERIC_ALL and
    # GENERIC_WRITE, which inherited rules can carry.
    $writeRights = [int64][System.Security.AccessControl.FileSystemRights] 'Write, Delete, DeleteSubdirectoriesAndFiles, ChangePermissions, TakeOwnership'
    $writeRights = $writeRights -bor 0x10000000 -bor 0x40000000
    foreach ($rule in $acl.Access) {
        if ($rule.AccessControlType -ne 'Allow' -or -not ([int64] $rule.FileSystemRights -band $writeRights)) { continue }
        if ($AdminSids -notcontains (Get-Sid $rule.IdentityReference)) {
            throw "$Path can be changed by $($rule.IdentityReference). Use a folder only administrators can write to (docs/testing.md)."
        }
    }
}

$BuildFolder = (Resolve-Path -LiteralPath $BuildFolder).Path.TrimEnd('\')
$sums = Join-Path $BuildFolder 'SHA256SUMS'
if (-not (Test-Path -LiteralPath $sums)) { throw "No SHA256SUMS in $BuildFolder" }

foreach ($path in @($PSScriptRoot, $BuildFolder)) {
    Assert-AdminOnly $path
    Get-ChildItem -LiteralPath $path -Recurse -Force | ForEach-Object { Assert-AdminOnly $_.FullName }
}

if ((Get-Sha256 $sums) -ne $Sha256.Trim().ToLowerInvariant()) {
    throw "SHA256SUMS doesn't match the build hash given. Don't install this build."
}
$expected = @{}
foreach ($line in Get-Content -LiteralPath $sums) {
    if ($line -match '^([0-9a-f]{64})  (.+)$') { $expected[$Matches[2]] = $Matches[1] }
    elseif ($line.Trim()) { throw "Unreadable line in SHA256SUMS: $line" }
}
$actual = @(Get-ChildItem -LiteralPath $BuildFolder -Recurse -File -Force | Where-Object { $_.FullName -ne $sums })
foreach ($file in $actual) {
    $relative = $file.FullName.Substring($BuildFolder.Length + 1).Replace('\', '/')
    if (-not $expected.ContainsKey($relative)) { throw "$relative isn't listed in SHA256SUMS" }
    if ((Get-Sha256 $file.FullName) -ne $expected[$relative]) { throw "$relative has the wrong SHA-256" }
}
if ($actual.Count -ne $expected.Count) { throw 'A file listed in SHA256SUMS is missing' }
if (-not $expected.ContainsKey('PCMonitor.Agent.exe')) { throw 'The build has no PCMonitor.Agent.exe' }
Write-Host "Build checked: $($actual.Count) file(s) match SHA256SUMS ($($Sha256.Trim()))."
$expected['PCMonitor.Agent.exe']
