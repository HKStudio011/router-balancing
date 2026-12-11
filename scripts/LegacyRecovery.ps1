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

function Get-FreeTcpPort {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = ([Net.IPEndPoint]$listener.LocalEndpoint).Port
    $listener.Stop()
    return $port
}

function Read-DevToolsText([string]$WebSocketUrl, [string]$Expression,
    [Threading.CancellationToken]$CancellationToken) {
    $socket = [Net.WebSockets.ClientWebSocket]::new()
    $content = [IO.MemoryStream]::new()
    try {
        [void]$socket.ConnectAsync([Uri]$WebSocketUrl, $CancellationToken).GetAwaiter().GetResult()
        $requestObject = @{
            id = 1
            method = "Runtime.evaluate"
            params = @{ expression = $Expression; returnByValue = $true }
        }
        $request = [Text.Encoding]::UTF8.GetBytes(($requestObject | ConvertTo-Json -Compress -Depth 4))
        [void]$socket.SendAsync([ArraySegment[byte]]::new($request), [Net.WebSockets.WebSocketMessageType]::Text,
            $true, $CancellationToken).GetAwaiter().GetResult()
        $buffer = New-Object byte[] 16384
        while ($true) {
            $result = $socket.ReceiveAsync([ArraySegment[byte]]::new($buffer),
                $CancellationToken).GetAwaiter().GetResult()
            if ($result.MessageType -eq [Net.WebSockets.WebSocketMessageType]::Close) {
                throw "DevTools closed before evaluation completed."
            }
            $content.Write($buffer, 0, $result.Count)
            if ($content.Length -gt 1048576) { throw "DevTools evaluation response is too large." }
            if (-not $result.EndOfMessage) { continue }
            $document = [Text.Encoding]::UTF8.GetString($content.ToArray()) | ConvertFrom-Json
            $content.SetLength(0)
            if ($document.id -ne 1) { continue }
            $text = $document.result.result.value
            [void]$socket.CloseAsync([Net.WebSockets.WebSocketCloseStatus]::NormalClosure, "done",
                $CancellationToken).GetAwaiter().GetResult()
            return $text
        }
    }
    finally {
        $content.Dispose()
        $socket.Dispose()
    }
}

function Test-DashboardReady([string]$BodyText) {
    if ([string]::IsNullOrWhiteSpace($BodyText)) { return $false }
    $status = $BodyText.Trim()
    return [string]::Equals($status, "Running", [StringComparison]::Ordinal) `
        -or [string]::Equals($status, "Đang chạy", [StringComparison]::Ordinal)
}

function Wait-LegacyDashboard([int]$DebugPort, [TimeSpan]$Timeout) {
    $deadline = [DateTime]::UtcNow.Add($Timeout)
    $lastError = $null
    $cancellation = [Threading.CancellationTokenSource]::new()
    $cancellation.CancelAfter($Timeout)
    try {
        while ([DateTime]::UtcNow -lt $deadline) {
            try {
                $targets = Invoke-RestMethod -Uri "http://127.0.0.1:$DebugPort/json/list" `
                    -TimeoutSec 1 -NoProxy
                $page = @($targets) | Where-Object { $_.type -eq "page" } | Select-Object -First 1
                if ($null -ne $page) {
                    $body = Read-DevToolsText -WebSocketUrl $page.webSocketDebuggerUrl `
                        -Expression "(() => { const dedicated = document.getElementById('dashboard-proxy-status'); if (dedicated) return dedicated.textContent.trim(); const title = Array.from(document.querySelectorAll('h1')).find(element => ['Dashboard', 'Bảng điều khiển'].includes(element.textContent.trim())); const status = title?.nextElementSibling?.querySelector('.mt-1.text-lg.font-medium'); return status?.textContent.trim() ?? ''; })()" `
                        -CancellationToken $cancellation.Token
                    if (Test-DashboardReady $body) { return }
                }
            }
            catch {
                $lastError = "$($_.Exception.Message) [$($_.InvocationInfo.ScriptLineNumber):$($_.InvocationInfo.OffsetInLine) $($_.InvocationInfo.Line.Trim())]"
            }
            Start-Sleep -Milliseconds 100
        }
        throw "Dashboard was not ready before the readiness deadline. Last error: $lastError"
    }
    finally {
        $cancellation.Dispose()
    }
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
        $debugPort = Get-FreeTcpPort
        $startInfo = [Diagnostics.ProcessStartInfo]::new()
        $startInfo.FileName = Join-Path $root "router-balancing.exe"
        $startInfo.WorkingDirectory = $root
        $startInfo.UseShellExecute = $false
        $startInfo.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = [IO.Path]::GetFullPath($StateDirectory)
        $startInfo.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = [IO.Path]::GetFullPath($RuntimeDirectory)
        $debugArgument = "--remote-debugging-port=$debugPort"
        $existingDebugArguments = $startInfo.Environment["WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"]
        $startInfo.Environment["WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"] = if ($existingDebugArguments) {
            "$existingDebugArguments $debugArgument"
        } else {
            $debugArgument
        }
        $legacyProcess = [Diagnostics.Process]::Start($startInfo)
        if ($null -eq $legacyProcess) { throw "Legacy App could not be started." }
        $legacyProcessId = $legacyProcess.Id
        Wait-LegacyReadiness -Process $legacyProcess -Timeout $readinessTimeout
        Wait-LegacyDashboard -DebugPort $debugPort -Timeout $readinessTimeout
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
