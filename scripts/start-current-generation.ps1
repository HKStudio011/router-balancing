$ErrorActionPreference = "Stop"
$stateDirectory = if ($env:ROUTER_BALANCING_DATA_DIRECTORY) { $env:ROUTER_BALANCING_DATA_DIRECTORY } else { Join-Path $env:APPDATA "router-balancing" }
$runtimeDirectory = if ($env:ROUTER_BALANCING_RUNTIME_DIRECTORY) { $env:ROUTER_BALANCING_RUNTIME_DIRECTORY } else { $stateDirectory }
$recordPath = Join-Path $runtimeDirectory "owner-launch.json"
if (-not (Test-Path -LiteralPath $recordPath)) { throw "Current generation manifest is missing." }
$record = Get-Content -LiteralPath $recordPath -Raw | ConvertFrom-Json
$appDirectory = Join-Path $record.generationDirectory "App"
$executable = Join-Path $appDirectory "router-balancing.exe"
if (-not (Test-Path -LiteralPath $executable)) { throw "Current App payload is missing." }
Start-Process -FilePath $executable -WorkingDirectory $appDirectory
