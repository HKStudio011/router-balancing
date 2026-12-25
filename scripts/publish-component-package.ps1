[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ReleaseId,
    [Parameter(Mandatory = $true)][string]$OutputRoot,
    [Parameter(Mandatory = $true)][string]$AppSource,
    [Parameter(Mandatory = $true)][string]$KeeperSource,
    [Parameter(Mandatory = $true)][string]$OwnerSource,
    [Parameter(Mandatory = $true)][string]$BootstrapperSource,
    [string]$RuntimeIdentifier = "win-x64"
)

$ErrorActionPreference = "Stop"
if ($ReleaseId -notmatch '^[A-Za-z0-9._-]+$') { throw "Invalid release identity." }
$root = [System.IO.Path]::GetFullPath($OutputRoot)
$final = Join-Path $root "package"
if (Test-Path -LiteralPath $final) { throw "Component package output already exists." }
$staging = Join-Path $root (".component-" + [Guid]::NewGuid().ToString("N"))

function Copy-Payload([string]$source, [string]$destination) {
    $resolved = [System.IO.Path]::GetFullPath($source)
    if (-not (Test-Path -LiteralPath $resolved -PathType Container)) {
        throw "Payload directory does not exist: $resolved"
    }
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    Copy-Item -Path (Join-Path $resolved "*") -Destination $destination -Recurse -Force
}

function Get-ComponentFiles([string]$component) {
    $files = @()
    $componentRoot = Join-Path $staging $component
    foreach ($file in Get-ChildItem -LiteralPath $componentRoot -File -Recurse) {
        $relative = [System.IO.Path]::GetRelativePath($staging, $file.FullName).Replace("\", "/")
        $files += [ordered]@{
            path = $relative
            sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }
    return @($files)
}

function Assert-PackageHygiene([string]$Root) {
    $forbiddenDirectories = @("Generations", "LegacyMigration", "LegacyBackup", "vite-project", "node_modules")
    $requiredFiles = @(
        "router-balancing.exe",
        "router-balancing.runtimeconfig.json",
        "hostfxr.dll",
        "App/router-balancing.exe",
        "App/RouterBalancing.Updater.exe",
        "Keeper/RouterBalancing.Keeper.exe",
        "Owner/RouterBalancing.SocketOwner.exe",
        "App/runtimes/win-x64/native/opencode-proxy.exe"
    )
    $violations = New-Object System.Collections.Generic.List[string]

    foreach ($directory in Get-ChildItem -LiteralPath $Root -Directory -Recurse) {
        $relative = [System.IO.Path]::GetRelativePath($Root, $directory.FullName).Replace("\", "/")
        if ($forbiddenDirectories -contains $directory.Name) {
            $violations.Add("$relative : forbidden development/migration directory")
        }
        if ($directory.Name -match "onnxruntime") {
            $violations.Add("$relative : forbidden OnnxRuntime artifact; trace required before packaging")
        }
    }

    foreach ($file in Get-ChildItem -LiteralPath $Root -File -Recurse) {
        $relative = [System.IO.Path]::GetRelativePath($Root, $file.FullName).Replace("\", "/")
        if ($file.Extension -ieq ".zip") {
            $violations.Add("$relative : nested package is not allowed")
        }
        if ($file.Name -match "onnxruntime") {
            $violations.Add("$relative : forbidden OnnxRuntime artifact; trace required before packaging")
        }
    }

    foreach ($relative in $requiredFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $Root $relative) -PathType Leaf)) {
            $violations.Add("$relative : required package entry is missing")
        }
    }

    if ($violations.Count -gt 0) {
        throw "Package hygiene violations:`n$($violations -join "`n")"
    }
}

try {
    $bootstrapper = [System.IO.Path]::GetFullPath($BootstrapperSource)
    $bootstrapperExe = Join-Path $bootstrapper "router-balancing.exe"
    if (-not (Test-Path -LiteralPath $bootstrapperExe -PathType Leaf)) {
        throw "Single-file root launcher is missing."
    }

    Copy-Payload $AppSource (Join-Path $staging "App")
    Copy-Payload $KeeperSource (Join-Path $staging "Keeper")
    Copy-Payload $OwnerSource (Join-Path $staging "Owner")
    foreach ($relative in @("App/router-balancing.exe", "App/RouterBalancing.Updater.exe",
        "Keeper/RouterBalancing.Keeper.exe", "Owner/RouterBalancing.SocketOwner.exe")) {
        if (-not (Test-Path -LiteralPath (Join-Path $staging $relative) -PathType Leaf)) {
            throw "Required component entry or included updater is missing: $relative"
        }
    }

    New-Item -ItemType Directory -Path $staging -Force | Out-Null
    Copy-Item -LiteralPath $bootstrapperExe -Destination (Join-Path $staging "router-balancing.exe")
    $hostfxr = Join-Path $staging "App/hostfxr.dll"
    if (-not (Test-Path -LiteralPath $hostfxr -PathType Leaf)) { throw "App hostfxr.dll is missing." }
    Copy-Item -LiteralPath $hostfxr -Destination (Join-Path $staging "hostfxr.dll")
    @'
{
  "runtimeOptions": {
    "tfm": "net10.0",
    "includedFrameworks": [
      {
        "name": "Microsoft.NETCore.App",
        "version": "10.0.0"
      }
    ]
  }
}
'@ | Set-Content -LiteralPath (Join-Path $staging "router-balancing.runtimeconfig.json") -Encoding utf8

    Assert-PackageHygiene $staging

    $components = @()
    foreach ($kind in @("App", "Owner", "Keeper")) {
        $components += [ordered]@{
            kind = $kind
            changed = $true
            version = $ReleaseId
            files = @(Get-ComponentFiles $kind)
        }
    }
    [ordered]@{
        releaseId = $ReleaseId
        protocolMajor = 1
        protocolMinorMinimum = 0
        protocolMinorMaximum = 0
        components = $components
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $staging "component-manifest.json") -Encoding utf8

    $files = @()
    foreach ($file in Get-ChildItem -LiteralPath $staging -File -Recurse) {
        $relative = [System.IO.Path]::GetRelativePath($staging, $file.FullName).Replace("\", "/")
        $files += [ordered]@{
            path = $relative
            sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }
    [ordered]@{
        releaseId = $ReleaseId
        runtimeIdentifier = $RuntimeIdentifier
        protocolMajor = 1
        protocolMinorMinimum = 0
        protocolMinorMaximum = 0
        rootEntryPoint = "router-balancing.exe"
        appEntryPoint = "App/router-balancing.exe"
        keeperEntryPoint = "Keeper/RouterBalancing.Keeper.exe"
        files = $files
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $staging "bundle.json") -Encoding utf8

    New-Item -ItemType Directory -Path $root -Force | Out-Null
    Move-Item -LiteralPath $staging -Destination $final
    Write-Output $final
}
catch {
    if (Test-Path -LiteralPath $staging) {
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
    }
    throw
}
