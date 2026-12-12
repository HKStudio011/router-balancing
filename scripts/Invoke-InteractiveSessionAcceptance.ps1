[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$TestDll,
    [Parameter(Mandatory)][string]$Filter,
    [Parameter(Mandatory)][string]$EvidenceRoot,
    [Parameter(Mandatory)][pscredential]$Credential,
    [Parameter(Mandatory)][string]$WorkingDirectory,
    [Parameter(Mandatory)][string]$Scenario
)

$ErrorActionPreference = "Stop"
$stage = "Initialize"
$username = $Credential.UserName
$fullUsername = "${env:COMPUTERNAME}\$username"
$password = $Credential.GetNetworkCredential().Password
if ([string]::IsNullOrWhiteSpace($password)) { throw "An interactive credential is required." }
$taskName = "RB-Acceptance-$Scenario-" + [Guid]::NewGuid().ToString("N")
$rdpFile = Join-Path $env:RUNNER_TEMP ($taskName + ".rdp")
$destination = Join-Path $EvidenceRoot $Scenario
New-Item -ItemType Directory -Path $destination -Force | Out-Null
$diagnostics = Join-Path $destination "interactive-session.log"
$terminalServerKey = "HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server"
$previousDeny = (Get-ItemProperty -Path $terminalServerKey -Name fDenyTSConnections).fDenyTSConnections
$groupChanged = $false
$taskCreated = $false
$credentialCreated = $false
$rdpProcess = $null
$sessionProcess = $null
$sessionId = $null
$exitCode = 1
$firewallRules = @()
$acceptedScenario = $Scenario -match '^[A-Za-z0-9._-]+$'
if (-not $acceptedScenario) { throw "Invalid acceptance scenario." }

function Get-AcceptanceSession([switch]$AnyState) {
    $lines = & qwinsta 2>$null
    foreach ($line in $lines) {
        if ($line -notmatch [regex]::Escape($username)) { continue }
        if (-not $AnyState -and $line -notmatch 'Active') { continue }
        $parts = ($line -replace '>', '').Trim() -split '\s+'
        $id = $parts | Where-Object { $_ -match '^\d+$' } | Select-Object -First 1
        if ($id) { return [pscustomobject]@{ Id = [int]$id; Line = $line } }
    }
    return $null
}

function Save-InteractiveScreenshot {
    try {
        Add-Type -AssemblyName System.Windows.Forms,System.Drawing
        $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
        $bitmap = [System.Drawing.Bitmap]::new($bounds.Width, $bounds.Height)
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        $graphics.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
        $path = Join-Path $destination "interactive-session.png"
        $bitmap.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
        $graphics.Dispose()
        $bitmap.Dispose()
    }
    catch {
        "ScreenshotError=$($_.Exception.Message)" | Out-File -LiteralPath $diagnostics -Append -Encoding utf8
    }
}

function Write-InteractiveEventDiagnostics {
    if ($rdpProcess) {
        "MstscExited=$($rdpProcess.HasExited)" | Out-File -LiteralPath $diagnostics -Append -Encoding utf8
        if ($rdpProcess.HasExited) { "MstscExitCode=$($rdpProcess.ExitCode)" | Out-File -LiteralPath $diagnostics -Append -Encoding utf8 }
    }
    $channels = @(
        "Microsoft-Windows-TerminalServices-RDPClient/Operational",
        "Microsoft-Windows-TerminalServices-RemoteConnectionManager/Operational",
        "Microsoft-Windows-RemoteDesktopServices-RdpCoreTS/Operational")
    foreach ($channel in $channels) {
        try {
            "Channel=$channel" | Out-File -LiteralPath $diagnostics -Append -Encoding utf8
            Get-WinEvent -LogName $channel -MaxEvents 15 -ErrorAction Stop |
                Select-Object TimeCreated,Id,LevelDisplayName,Message |
                Format-List | Out-File -LiteralPath $diagnostics -Append -Encoding utf8
        }
        catch {
            "ChannelError=$($_.Exception.Message)" | Out-File -LiteralPath $diagnostics -Append -Encoding utf8
        }
    }
    try {
        Get-WinEvent -FilterHashtable @{ LogName = "Security"; Id = 4625; StartTime = [DateTime]::Now.AddMinutes(-10) } -ErrorAction Stop |
            Select-Object -First 10 TimeCreated,Id,Message |
            Format-List | Out-File -LiteralPath $diagnostics -Append -Encoding utf8
    }
    catch {
        "SecurityLogError=$($_.Exception.Message)" | Out-File -LiteralPath $diagnostics -Append -Encoding utf8
    }
}

try {
    $stage = "InstallRdpSessionHost"
    $sessionHost = Get-WindowsFeature -Name RDS-RD-Server
    if (-not $sessionHost.Installed) {
        $installation = Install-WindowsFeature -Name RDS-RD-Server -IncludeManagementTools
        if ($installation.RestartNeeded) {
            throw "RD Session Host installation requires a restart; use an interactive Windows VM instead."
        }
    }

    $stage = "RemoteDesktopUsers"
    $members = @(Get-LocalGroupMember -Group "Remote Desktop Users" -ErrorAction SilentlyContinue)
    if ($members.Name -notcontains $fullUsername) {
        Add-LocalGroupMember -Group "Remote Desktop Users" -Member $fullUsername
        $groupChanged = $true
    }

    $stage = "EnableRdp"
    Set-ItemProperty -Path $terminalServerKey -Name fDenyTSConnections -Value 0
    $firewallRules = @(Get-NetFirewallRule -DisplayGroup "Remote Desktop" -ErrorAction SilentlyContinue |
        Where-Object { -not $_.Enabled })
    if ($firewallRules.Count -gt 0) { $firewallRules | Enable-NetFirewallRule }

    $stage = "CreateRdpCredential"
    & cmdkey /generic:TERMSRV/localhost /user:$fullUsername /pass:$password | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "cmdkey failed." }
    $credentialCreated = $true
    @'
screen mode id:i:1
desktopwidth:i:1024
desktopheight:i:768
authentication level:i:0
prompt for credentials:i:0
negotiate security layer:i:1
enablecredsspsupport:i:1
'@ | Set-Content -LiteralPath $rdpFile -Encoding ascii

    $stage = "StartRdpSession"
    $rdpProcess = Start-Process -FilePath "mstsc.exe" -ArgumentList @("`"$rdpFile`"") -PassThru
    $sessionDeadline = [DateTime]::UtcNow.AddSeconds(90)
    $session = $null
    while ([DateTime]::UtcNow -lt $sessionDeadline) {
        $session = Get-AcceptanceSession
        if ($session) { break }
        if ($rdpProcess.HasExited) { break }
        Start-Sleep -Seconds 2
    }
    if (-not $session) {
        $stage = "AttachConsoleSession"
        $sessionStart = [Diagnostics.ProcessStartInfo]::new()
        $sessionStart.FileName = "pwsh.exe"
        $sessionStart.UseShellExecute = $false
        $sessionStart.UserName = $username
        $sessionStart.Password = $Credential.Password
        $sessionStart.Domain = $env:COMPUTERNAME
        $sessionStart.LoadUserProfile = $true
        $sessionStart.ArgumentList.Add("-NoProfile")
        $sessionStart.ArgumentList.Add("-Command")
        $sessionStart.ArgumentList.Add("Start-Sleep -Seconds 1800")
        $sessionProcess = [Diagnostics.Process]::Start($sessionStart)
        $sessionDeadline = [DateTime]::UtcNow.AddSeconds(45)
        while ([DateTime]::UtcNow -lt $sessionDeadline) {
            $session = Get-AcceptanceSession -AnyState
            if ($session) { break }
            if ($sessionProcess.HasExited) { throw "Console session helper exited with code $($sessionProcess.ExitCode)." }
            Start-Sleep -Seconds 2
        }
        if ($session) {
            & tscon $session.Id /dest:console
            if ($LASTEXITCODE -ne 0) { throw "tscon failed with exit code $LASTEXITCODE." }
            $session = $null
            $sessionDeadline = [DateTime]::UtcNow.AddSeconds(30)
            while ([DateTime]::UtcNow -lt $sessionDeadline) {
                $session = Get-AcceptanceSession
                if ($session) { break }
                Start-Sleep -Seconds 1
            }
        }
    }
    if (-not $session) {
        & qwinsta 2>$null | Out-File -LiteralPath $diagnostics -Encoding utf8
        throw "No interactive session appeared after RDP and console attach."
    }
    $sessionId = $session.Id
    $session.Line | Out-File -LiteralPath $diagnostics -Encoding utf8

    $stage = "CreateInteractiveTask"
    $script = Join-Path $WorkingDirectory "scripts/Invoke-UnelevatedAcceptance.ps1"
    $arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$script`" -TestDll `"$TestDll`" " +
        "-Filter `"$Filter`" -EvidenceRoot `"$EvidenceRoot`" " +
        "-WorkingDirectory `"$WorkingDirectory`" -Scenario `"$Scenario`" -Interactive"
    $action = "pwsh.exe $arguments"
    & schtasks /Create /TN $taskName /TR $action /SC ONCE /ST 00:00 `
        /RU $fullUsername /RP $password /IT /RL LIMITED /F | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Interactive task registration failed." }
    $taskCreated = $true
    & schtasks /Run /TN $taskName | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Interactive task start failed." }

    $stage = "RunInteractiveTask"
    $taskDeadline = [DateTime]::UtcNow.AddMinutes(30)
    do {
        $task = Get-ScheduledTask -TaskName $taskName
        if ($task.State -eq "Ready") { break }
        Start-Sleep -Seconds 5
    } while ([DateTime]::UtcNow -lt $taskDeadline)
    if ($task.State -ne "Ready") { throw "Interactive task did not finish within 30 minutes." }
    $result = Get-ScheduledTaskInfo -TaskName $taskName
    $exitCode = $result.LastTaskResult
}
catch {
    Save-InteractiveScreenshot
    Write-InteractiveEventDiagnostics
    "Stage=$stage`n$($_.Exception.Message)" | Out-File -LiteralPath $diagnostics -Append -Encoding utf8
    Write-Error "Interactive acceptance failed at $stage. See $diagnostics"
}
finally {
    if ($taskCreated) { & schtasks /Delete /TN $taskName /F | Out-Null }
    if ($sessionId) { & logoff $sessionId 2>$null }
    if ($sessionProcess) {
        try {
            if (-not $sessionProcess.HasExited) { $sessionProcess.Kill() }
            $sessionProcess.WaitForExit(10000)
        }
        catch { }
        $sessionProcess.Dispose()
    }
    if ($rdpProcess) {
        try {
            if (-not $rdpProcess.HasExited) { $rdpProcess.Kill() }
            $rdpProcess.WaitForExit(10000)
        }
        catch { }
        $rdpProcess.Dispose()
    }
    if ($credentialCreated) { & cmdkey /delete:TERMSRV/localhost | Out-Null }
    if (Test-Path -LiteralPath $rdpFile) { Remove-Item -LiteralPath $rdpFile -Force -ErrorAction SilentlyContinue }
    Set-ItemProperty -Path $terminalServerKey -Name fDenyTSConnections -Value $previousDeny
    if ($firewallRules.Count -gt 0) { $firewallRules | Disable-NetFirewallRule }
    if ($groupChanged) {
        Remove-LocalGroupMember -Group "Remote Desktop Users" -Member $fullUsername -ErrorAction SilentlyContinue
    }
}

exit $exitCode
