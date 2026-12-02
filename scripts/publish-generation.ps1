[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ReleaseId,
    [Parameter(Mandatory = $true)][string]$OutputRoot,
    [string]$RuntimeIdentifier = "win-x64",
    [string]$Configuration = "Release",
    [string]$AppSource,
    [string]$KeeperSource,
    [string]$OwnerSource,
    [string]$AdditionalPayloadDirectory
)

$ErrorActionPreference = "Stop"
if ($ReleaseId -notmatch '^[A-Za-z0-9._-]+$') { throw "Invalid release identity." }
$root = [System.IO.Path]::GetFullPath($OutputRoot)
$final = [System.IO.Path]::GetFullPath((Join-Path $root "Generations/$ReleaseId"))
$expectedParent = [System.IO.Path]::GetFullPath((Join-Path $root "Generations"))
if ([System.IO.Path]::GetDirectoryName($final) -ne $expectedParent) { throw "Invalid generation output path." }
if (Test-Path -LiteralPath $final) { throw "Generation release already exists and is immutable." }

$staging = Join-Path $root (".staging-" + [Guid]::NewGuid().ToString("N"))
try {
    $appOut = Join-Path $staging "App"
    $keeperOut = Join-Path $staging "Keeper"
    $ownerOut = Join-Path $staging "Owner"
    New-Item -ItemType Directory -Path $appOut, $keeperOut, $ownerOut -Force | Out-Null
    if ($AppSource -or $KeeperSource) {
        if (-not $AppSource -or -not $KeeperSource) { throw "AppSource and KeeperSource must be supplied together." }
        Copy-Item -Path (Join-Path $AppSource "*") -Destination $appOut -Recurse -Force
        Copy-Item -Path (Join-Path $KeeperSource "*") -Destination $keeperOut -Recurse -Force
        if ($OwnerSource) { Copy-Item -Path (Join-Path $OwnerSource "*") -Destination $ownerOut -Recurse -Force }
    }
    else {
        & dotnet publish "router-balancing/router-balancing.csproj" -f "net10.0-windows10.0.19041.0" `
            -c $Configuration -r $RuntimeIdentifier --self-contained true -p:UseMonoRuntime=false -o $appOut
        if ($LASTEXITCODE -ne 0) { throw "App publish failed." }
        & dotnet publish "src/RouterBalancing.Keeper/RouterBalancing.Keeper.csproj" `
            -c $Configuration -r $RuntimeIdentifier --self-contained true -o $keeperOut
        if ($LASTEXITCODE -ne 0) { throw "Keeper publish failed." }
        & dotnet publish "src/RouterBalancing.SocketOwner/RouterBalancing.SocketOwner.csproj" `
            -c $Configuration -r $RuntimeIdentifier --self-contained true -o $ownerOut
        if ($LASTEXITCODE -ne 0) { throw "Socket Owner publish failed." }
    }

    if ($AdditionalPayloadDirectory) {
        $additional = [System.IO.Path]::GetFullPath($AdditionalPayloadDirectory)
        if (-not (Test-Path -LiteralPath $additional -PathType Container)) {
            throw "Additional payload directory does not exist."
        }
        foreach ($file in Get-ChildItem -LiteralPath $additional -File -Recurse) {
            $relative = [System.IO.Path]::GetRelativePath($additional, $file.FullName)
            if ([string]::Equals($relative, "bundle.json", [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Additional payload cannot supply its own bundle.json."
            }
            $destination = Join-Path $staging $relative
            if (Test-Path -LiteralPath $destination) {
                throw "Additional payload collides with generation payload: $relative"
            }
            $parent = Split-Path -Parent $destination
            New-Item -ItemType Directory -Path $parent -Force | Out-Null
            Copy-Item -LiteralPath $file.FullName -Destination $destination
        }
    }

    $files = @()
    foreach ($file in Get-ChildItem -LiteralPath $staging -File -Recurse) {
        $relative = [System.IO.Path]::GetRelativePath($staging, $file.FullName).Replace("\", "/")
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $files += [ordered]@{ path = $relative; sha256 = $hash }
    }
    $manifest = [ordered]@{
        releaseId = $ReleaseId
        runtimeIdentifier = $RuntimeIdentifier
        protocolMajor = 1
        protocolMinorMinimum = 0
        protocolMinorMaximum = 0
        appEntryPoint = "App/router-balancing.exe"
        keeperEntryPoint = "Keeper/RouterBalancing.Keeper.exe"
        files = $files
    }
    $manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $staging "bundle.json") -Encoding utf8
    New-Item -ItemType Directory -Path $expectedParent -Force | Out-Null
    Move-Item -LiteralPath $staging -Destination $final
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "router-balancing-launcher.cmd") -Destination (Join-Path $root "router-balancing-launcher.cmd") -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "start-current-generation.ps1") -Destination (Join-Path $root "start-current-generation.ps1") -Force
    Write-Output $final
}
catch {
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue }
    throw
}
