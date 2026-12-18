[CmdletBinding()]
param(
    [string]$InstallRoot = $PSScriptRoot,
    [string]$StateDirectory = $(if ($env:ROUTER_BALANCING_DATA_DIRECTORY) {
        $env:ROUTER_BALANCING_DATA_DIRECTORY
    } else {
        Join-Path $env:APPDATA "router-balancing"
    }),
    [string]$RuntimeDirectory = $(if ($env:ROUTER_BALANCING_RUNTIME_DIRECTORY) {
        $env:ROUTER_BALANCING_RUNTIME_DIRECTORY
    } else {
        $StateDirectory
    }),
    [switch]$NoLaunch
)

$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Path $StateDirectory -Force | Out-Null
New-Item -ItemType Directory -Path $RuntimeDirectory -Force | Out-Null
$outcomePath = Join-Path $StateDirectory "legacy-recovery-result.json"

function Write-RecoveryOutcome([string]$State, [string]$ErrorMessage, [Nullable[int]]$LegacyProcessId) {
    [ordered]@{
        state = $State
        releaseId = $null
        generationDirectory = $null
        appProcessId = $null
        legacyProcessId = $LegacyProcessId
        error = $ErrorMessage
        processExitCode = $(if ($State -eq "RolledBack" -or $State -eq "FilesRestored") { 0 } else { 1 })
    } | ConvertTo-Json | Set-Content -LiteralPath $outcomePath -Encoding utf8
}

function Wait-LegacyReadiness([Diagnostics.Process]$Process, [TimeSpan]$Timeout) {
    $deadline = [DateTime]::UtcNow.Add($Timeout)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($Process.HasExited) { throw "Legacy App exited with code $($Process.ExitCode) before becoming healthy." }
        $listeners = @(Get-NetTCPConnection -State Listen -OwningProcess $Process.Id -ErrorAction SilentlyContinue)
        foreach ($listener in $listeners) {
            try {
                $response = Invoke-WebRequest -Uri "http://127.0.0.1:$($listener.LocalPort)/health" `
                    -TimeoutSec 1 -NoProxy -UseBasicParsing
                if ($response.StatusCode -eq 200) { return }
            }
            catch {
                # Listener có thể vừa bind nhưng chưa sẵn sàng; tiếp tục tới deadline.
            }
        }
        Start-Sleep -Milliseconds 100
    }
    throw "Legacy App did not expose a healthy listener before the readiness deadline."
}

function Move-GenerationalStateToQuarantine([string]$RuntimeStateDirectory) {
    $relativePaths = @(
        "owner-launch.json",
        "current-generation.json",
        "runtime/owner-epoch",
        "runtime/ui-owner.json",
        "runtime/updater-owner.json"
    )
    $quarantine = $null
    foreach ($relative in $relativePaths) {
        $source = Join-Path $RuntimeStateDirectory $relative
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { continue }
        if ($null -eq $quarantine) {
            $quarantine = Join-Path $RuntimeStateDirectory `
                "legacy-rollback-state/$([DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffZ'))-$([Guid]::NewGuid().ToString('N'))"
            New-Item -ItemType Directory -Path $quarantine -Force | Out-Null
        }
        $destination = Join-Path $quarantine $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
        Move-Item -LiteralPath $source -Destination $destination
    }
}

$legacyProcess = $null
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

    Move-GenerationalStateToQuarantine -RuntimeStateDirectory $RuntimeDirectory
    $legacyProcessId = $null
    $outcomeState = "FilesRestored"
    if (-not $NoLaunch) {
        [int]$readinessSeconds = 60
        if ($env:ROUTER_BALANCING_READINESS_TIMEOUT_SECONDS) {
            [void][int]::TryParse($env:ROUTER_BALANCING_READINESS_TIMEOUT_SECONDS, [ref]$readinessSeconds)
        }
        $readinessTimeout = [TimeSpan]::FromSeconds($readinessSeconds)
        $startInfo = [Diagnostics.ProcessStartInfo]::new()
        $startInfo.FileName = Join-Path $root "router-balancing.exe"
        $startInfo.WorkingDirectory = $root
        $startInfo.UseShellExecute = $false
        $startInfo.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = [IO.Path]::GetFullPath($StateDirectory)
        $startInfo.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = [IO.Path]::GetFullPath($RuntimeDirectory)
        $legacyProcess = [Diagnostics.Process]::Start($startInfo)
        if ($null -eq $legacyProcess) { throw "Legacy App could not be started." }
        $legacyProcessId = $legacyProcess.Id
        Wait-LegacyReadiness -Process $legacyProcess -Timeout $readinessTimeout
        $outcomeState = "RolledBack"
    }
    Write-RecoveryOutcome -State $outcomeState -ErrorMessage $null -LegacyProcessId $legacyProcessId
    exit 0
}
catch {
    $failure = $_.Exception.Message
    if ($null -ne $legacyProcess) {
        try {
            if (-not $legacyProcess.HasExited) {
                $legacyProcess.Kill($true)
                if (-not $legacyProcess.WaitForExit(10000)) { throw "Legacy App did not exit during recovery cleanup." }
            }
        }
        catch {
            $failure = "$failure Legacy cleanup failed: $($_.Exception.Message)"
        }
    }
    try {
        Write-RecoveryOutcome -State "RecoveryRequired" -ErrorMessage $failure -LegacyProcessId $null
    }
    catch {
        "RecoveryRequired`nError=$failure`nOutcomePersistenceError=$($_.Exception.Message)" |
            Set-Content -LiteralPath (Join-Path $StateDirectory "legacy-recovery-fallback.log") -Encoding utf8
    }
    exit 1
}
