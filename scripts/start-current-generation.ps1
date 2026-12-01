$ErrorActionPreference = "Stop"
$recordPath = Join-Path $env:APPDATA "router-balancing/current-generation.json"
if (-not (Test-Path -LiteralPath $recordPath)) { throw "Current generation manifest is missing." }
$record = Get-Content -LiteralPath $recordPath -Raw | ConvertFrom-Json
$appDirectory = Join-Path $record.generationDirectory "App"
$executable = Join-Path $appDirectory "router-balancing.exe"
if (-not (Test-Path -LiteralPath $executable)) { throw "Current App payload is missing." }
Start-Process -FilePath $executable -WorkingDirectory $appDirectory
