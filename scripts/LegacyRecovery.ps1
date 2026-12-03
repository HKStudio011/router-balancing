[CmdletBinding()]
param(
    [string]$InstallRoot = $PSScriptRoot,
    [string]$StateDirectory = $(if ($env:ROUTER_BALANCING_DATA_DIRECTORY) {
        $env:ROUTER_BALANCING_DATA_DIRECTORY
    } else {
        Join-Path $env:APPDATA "router-balancing"
    }),
    [switch]$NoLaunch
)

$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Path $StateDirectory -Force | Out-Null
$outcomePath = Join-Path $StateDirectory "legacy-recovery-result.json"

function Write-RecoveryOutcome([string]$State, [string]$ErrorMessage, [Nullable[int]]$LegacyProcessId) {
    [ordered]@{
        state = $State
        releaseId = $null
        generationDirectory = $null
        appProcessId = $null
        legacyProcessId = $LegacyProcessId
        error = $ErrorMessage
        processExitCode = $(if ($State -eq "RolledBack") { 0 } else { 1 })
    } | ConvertTo-Json | Set-Content -LiteralPath $outcomePath -Encoding utf8
}

try {
    $root = [IO.Path]::GetFullPath($InstallRoot)
    $backup = [IO.Path]::GetFullPath((Join-Path $root "LegacyBackup/v1.12.4"))
    $manifest = Get-Content -LiteralPath (Join-Path $backup "manifest.json") -Raw | ConvertFrom-Json
    if ($manifest.sourceVersion -ne "1.12.4.0") { throw "Legacy backup version is incompatible." }

    $files = @()
    foreach ($file in $manifest.files) {
        $relative = [string]$file.path
        if ([IO.Path]::GetFileName($relative) -ne $relative) {
            throw "Legacy backup only supports root entrypoint files."
        }
        $source = Join-Path $backup $relative
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
            throw "Legacy backup file is missing: $relative"
        }
        if ((Get-Item -LiteralPath $source).Length -ne [long]$file.length) {
            throw "Legacy backup length mismatch: $relative"
        }
        $hash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($hash -ne $file.sha256) { throw "Legacy backup hash mismatch: $relative" }
        $files += [pscustomobject]@{ Path = $relative; Source = $source; Hash = $hash }
    }
    if ($files.Count -eq 0) { throw "Legacy backup is empty." }

    foreach ($file in $files) {
        $destination = Join-Path $root $file.Path
        Copy-Item -LiteralPath $file.Source -Destination $destination -Force
        $actual = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $file.Hash) { throw "Restored legacy hash mismatch: $($file.Path)" }
    }

    $legacyProcessId = $null
    if (-not $NoLaunch) {
        $legacyProcessId = (Start-Process -FilePath (Join-Path $root "router-balancing.exe") `
            -WorkingDirectory $root -PassThru).Id
    }
    Write-RecoveryOutcome -State "RolledBack" -ErrorMessage $null -LegacyProcessId $legacyProcessId
    exit 0
}
catch {
    $failure = $_.Exception.Message
    try {
        Write-RecoveryOutcome -State "RecoveryRequired" -ErrorMessage $failure -LegacyProcessId $null
    }
    catch {
        "RecoveryRequired`nError=$failure`nOutcomePersistenceError=$($_.Exception.Message)" |
            Set-Content -LiteralPath (Join-Path $StateDirectory "legacy-recovery-fallback.log") -Encoding utf8
    }
    exit 1
}
