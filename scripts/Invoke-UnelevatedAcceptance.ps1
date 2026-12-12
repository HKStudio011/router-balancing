[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$TestDll,
    [Parameter(Mandatory)][string]$Filter,
    [Parameter(Mandatory)][string]$EvidenceRoot,
    [Parameter()][pscredential]$Credential,
    [Parameter(Mandatory)][string]$WorkingDirectory,
    [Parameter(Mandatory)][string]$Scenario,
    [switch]$Interactive
)

$ErrorActionPreference = "Stop"
if (-not $Interactive -and $null -eq $Credential) { throw "Credential is required outside an interactive session." }
$destination = Join-Path $EvidenceRoot $Scenario
New-Item -ItemType Directory -Path $destination -Force | Out-Null
$stdoutPath = Join-Path $destination "runner-stdout.log"
$stderrPath = Join-Path $destination "runner-stderr.log"
$profileRoot = Join-Path $env:RUNNER_TEMP "rb-acceptance-$Scenario"
$tempRoot = Join-Path $profileRoot "temp"
$appData = Join-Path $profileRoot "appdata"
$localAppData = Join-Path $profileRoot "localappdata"
foreach ($directory in @($profileRoot, $tempRoot, $appData, $localAppData)) {
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    if (-not $Interactive) {
        & icacls $directory /grant "${env:COMPUTERNAME}\$($Credential.UserName):(OI)(CI)F" /T | Out-Null
    }
}
$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = (Get-Command dotnet -CommandType Application).Source
$start.WorkingDirectory = $WorkingDirectory
$start.UseShellExecute = $false
if (-not $Interactive) {
    $start.UserName = $Credential.UserName
    $start.Password = $Credential.Password
    $start.Domain = $env:COMPUTERNAME
    $start.LoadUserProfile = $true
}
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$start.Environment["ROUTER_BALANCING_ACCEPTANCE_EVIDENCE"] = $EvidenceRoot
$start.Environment["GH_TOKEN"] = $env:GH_TOKEN
$start.Environment["TEMP"] = $tempRoot
$start.Environment["TMP"] = $tempRoot
$start.Environment["USERPROFILE"] = $profileRoot
$start.Environment["HOME"] = $profileRoot
$start.Environment["DOTNET_CLI_HOME"] = $profileRoot
$start.Environment["APPDATA"] = $appData
$start.Environment["LOCALAPPDATA"] = $localAppData
$start.ArgumentList.Add($TestDll)
$start.ArgumentList.Add("--explicit")
$start.ArgumentList.Add("on")
$start.ArgumentList.Add("--filter-method")
$start.ArgumentList.Add($Filter)

$process = [Diagnostics.Process]::Start($start)
if ($null -eq $process) { throw "Cannot start unelevated acceptance process." }
try {
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    $outputText = $stdout.GetAwaiter().GetResult()
    $errorText = $stderr.GetAwaiter().GetResult()
    [IO.File]::WriteAllText($stdoutPath, $outputText)
    [IO.File]::WriteAllText($stderrPath, $errorText)
    if ($process.ExitCode -ne 0) { throw "Acceptance failed with exit code $($process.ExitCode): $errorText" }
    if ($outputText -notmatch "succeeded:\s*1" -or $outputText -notmatch "skipped:\s*0") {
        throw "Acceptance did not execute exactly one successful, non-skipped test. Runner output: $outputText"
    }
}
finally {
    $process.Dispose()
}
