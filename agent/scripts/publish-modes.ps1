<#
.SYNOPSIS
    Publishes the agent in each publish mode, measures the size, and writes a SHA256SUMS file per mode.

.DESCRIPTION
    Used by CI ("Windows agent builds") and for the size figures in docs/decisions/0001-windows-agent.md. This only
    builds: it never runs or installs the agent. Native AOT needs the C++ build tools, which the GitHub Windows
    runners have.

    The chosen mode (aot) restores with the committed lock files in locked mode. The other modes exist only for the
    comparison, and restore into a scratch lock file, so they can't change the committed ones.

    Each mode's folder gets a SHA256SUMS file listing every file in it. Its own SHA-256 is the "build hash" that
    install-hello.ps1 checks, so one value covers every file in the build.

.EXAMPLE
    ./scripts/publish-modes.ps1 -Out ../agent-out -Summary $env:GITHUB_STEP_SUMMARY
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Out,
    [string[]] $Modes = @('framework-dependent', 'self-contained', 'single-file', 'single-file-trimmed', 'aot'),
    [string] $Summary
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# 'pwsh -File' passes a comma-separated list as one string.
$Modes = @($Modes -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$project = Join-Path $PSScriptRoot '../src/PCMonitor.Agent/PCMonitor.Agent.csproj'
$scratch = Join-Path ([System.IO.Path]::GetTempPath()) "pcmonitor-agent-locks-$PID"
New-Item -ItemType Directory -Force -Path $Out, $scratch | Out-Null
$Out = (Resolve-Path $Out).Path

$modeArgs = @{
    'framework-dependent' = @('-p:PublishAot=false', '-p:SelfContained=false')
    'self-contained'      = @('-p:PublishAot=false', '-p:SelfContained=true')
    'single-file'         = @('-p:PublishAot=false', '-p:SelfContained=true', '-p:PublishSingleFile=true')
    'single-file-trimmed' = @('-p:PublishAot=false', '-p:SelfContained=true', '-p:PublishSingleFile=true',
                              '-p:PublishTrimmed=true')
    'aot'                 = @('-p:PublishAot=true', '-p:RestoreLockedMode=true')
}

function Get-Sha256([string] $Path) {
    (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

$rows = foreach ($mode in $Modes) {
    if (-not $modeArgs.ContainsKey($mode)) { throw "Unknown mode '$mode'" }
    $dir = Join-Path $Out $mode
    if (Test-Path $dir) { Remove-Item -Recurse -Force $dir }

    $extra = @($modeArgs[$mode])
    if ($mode -ne 'aot') { $extra += "-p:NuGetLockFilePath=$(Join-Path $scratch "$mode.lock.json")" }
    Write-Host "::group::Publish $mode"
    & dotnet publish $project -c Release -r win-x64 -o $dir @extra | Out-Host
    $code = $LASTEXITCODE
    Write-Host '::endgroup::'
    if ($code -ne 0) { throw "dotnet publish failed for $mode (exit $code)" }

    # Debug symbols aren't shipped, so they're not counted.
    Get-ChildItem -LiteralPath $dir -Recurse -Filter *.pdb | Remove-Item -Force

    $files = @(Get-ChildItem -LiteralPath $dir -Recurse -File | Sort-Object FullName)
    $lines = foreach ($f in $files) {
        $relative = $f.FullName.Substring($dir.Length + 1).Replace('\', '/')
        "$(Get-Sha256 $f.FullName)  $relative"
    }
    $sums = Join-Path $dir 'SHA256SUMS'
    [System.IO.File]::WriteAllText($sums, (($lines -join "`n") + "`n"))

    $bytes = ($files | Measure-Object -Property Length -Sum).Sum
    [pscustomobject]@{
        Mode      = $mode
        Files     = $files.Count
        SizeMB    = [math]::Round($bytes / 1MB, 1)
        ExeSha256 = Get-Sha256 (Join-Path $dir 'PCMonitor.Agent.exe')
        BuildHash = Get-Sha256 $sums
    }
}

Remove-Item -Recurse -Force $scratch -ErrorAction SilentlyContinue
# A list, not a table, so the log shows the hashes in full.
$rows | Format-List | Out-String | Write-Host

if ($Summary) {
    $md = @(
        '## Windows agent: publish modes'
        ''
        'Sizes exclude debug symbols. **Build hash** is the SHA-256 of the folder''s `SHA256SUMS`, which'
        '`install-hello.ps1 -Sha256` checks; it covers every file in that folder.'
        ''
        '| Mode | Files | Size (MB) | PCMonitor.Agent.exe SHA-256 | Build hash |'
        '|---|---:|---:|---|---|'
    )
    $md += $rows | ForEach-Object { "| $($_.Mode) | $($_.Files) | $($_.SizeMB) | ``$($_.ExeSha256)`` | ``$($_.BuildHash)`` |" }
    Add-Content -LiteralPath $Summary -Value ($md -join "`n") -Encoding utf8
}
