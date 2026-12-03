[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ReleaseId,
    [Parameter(Mandatory = $true)][string]$PackageId,
    [Parameter(Mandatory = $true)][string]$OutputRoot,
    [Parameter(Mandatory = $true)][string]$AppSource,
    [Parameter(Mandatory = $true)][string]$KeeperSource,
    [Parameter(Mandatory = $true)][string]$OwnerSource,
    [Parameter(Mandatory = $true)][string]$BootstrapperSource,
    [Parameter(Mandatory = $true)][string]$LegacyBackupSource
)

$ErrorActionPreference = "Stop"
if ($ReleaseId -notmatch '^[A-Za-z0-9._-]+$') { throw "Invalid release identity." }
if ($PackageId -ne "v$ReleaseId") { throw "Package identity must be v$ReleaseId." }
$migrationReleaseId = "$ReleaseId-legacy"
$root = [System.IO.Path]::GetFullPath($OutputRoot)
$staging = Join-Path $root (".bridge-" + [Guid]::NewGuid().ToString("N"))

try {
    $bootstrapper = [System.IO.Path]::GetFullPath($BootstrapperSource)
    $unexpected = @(Get-ChildItem -LiteralPath $bootstrapper -File |
        Where-Object { $_.Name -ne "router-balancing.exe" -and $_.Extension -ne ".pdb" })
    if ($unexpected.Count -gt 0 -or (Get-ChildItem -LiteralPath $bootstrapper -Directory).Count -gt 0) {
        throw "Bootstrapper managed or unexpected payload files are not allowed at the legacy root."
    }
    $bootstrapperExe = Join-Path $bootstrapper "router-balancing.exe"
    if (-not (Test-Path -LiteralPath $bootstrapperExe -PathType Leaf)) {
        throw "Single-file bootstrapper executable is missing."
    }

    $legacy = [System.IO.Path]::GetFullPath($LegacyBackupSource)
    $legacyExe = Join-Path $legacy "router-balancing.exe"
    $legacyVersion = (Get-Item -LiteralPath $legacyExe).VersionInfo.FileVersion
    if ($legacyVersion -ne "1.12.4.0") {
        throw "Legacy backup must have exact FileVersion 1.12.4.0."
    }

    $nestedRoot = Join-Path $root "nested"
    $nested = & (Join-Path $PSScriptRoot "publish-generation.ps1") `
        -ReleaseId $migrationReleaseId -OutputRoot $nestedRoot `
        -AppSource $AppSource -KeeperSource $KeeperSource -OwnerSource $OwnerSource

    $additional = Join-Path $staging "additional"
    $migration = Join-Path $additional "LegacyMigration"
    $backup = Join-Path $additional "LegacyBackup/v1.12.4"
    New-Item -ItemType Directory -Path $migration, $backup -Force | Out-Null
    Copy-Item -LiteralPath $bootstrapperExe -Destination (Join-Path $additional "router-balancing.exe")
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "LegacyRecovery.ps1") -Destination $additional
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "LegacyRecovery.cmd") -Destination $additional
    Copy-Item -LiteralPath (Join-Path $AppSource "hostfxr.dll") -Destination (Join-Path $additional "hostfxr.dll")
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
'@ | Set-Content -LiteralPath (Join-Path $additional "router-balancing.runtimeconfig.json") -Encoding utf8

    $package = Join-Path $migration "package.zip"
    Compress-Archive -Path "$nested/*" -DestinationPath $package
    if ([string]::IsNullOrWhiteSpace($env:UPDATE_SIGNING_KEY)) {
        throw "UPDATE_SIGNING_KEY is required to sign the nested migration package."
    }
    $ecdsa = [System.Security.Cryptography.ECDsa]::Create()
    try {
        $read = 0
        $ecdsa.ImportPkcs8PrivateKey([Convert]::FromBase64String($env:UPDATE_SIGNING_KEY), [ref]$read)
        $hash = [System.Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes($package))
        $signature = $ecdsa.SignHash($hash)
        [IO.File]::WriteAllText("$package.sig", [Convert]::ToBase64String($signature))
    }
    finally {
        $ecdsa.Dispose()
    }

    [ordered]@{
        releaseId = $migrationReleaseId
        packagePath = "LegacyMigration/package.zip"
        signaturePath = "LegacyMigration/package.zip.sig"
        legacyBackupPath = "LegacyBackup/v1.12.4"
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $migration "metadata.json") -Encoding utf8

    $backupFiles = @()
    foreach ($name in @("router-balancing.exe", "router-balancing.deps.json",
        "router-balancing.runtimeconfig.json", "hostfxr.dll")) {
        $source = Join-Path $legacy $name
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
            throw "Required v1.12.4 backup file is missing: $name"
        }
        Copy-Item -LiteralPath $source -Destination (Join-Path $backup $name)
        $backupFiles += [ordered]@{
            path = $name
            sha256 = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant()
            length = (Get-Item -LiteralPath $source).Length
        }
    }
    $outerRootFiles = @("router-balancing.exe", "router-balancing.runtimeconfig.json", "hostfxr.dll",
        "LegacyRecovery.ps1", "LegacyRecovery.cmd")
    $legacyRootFiles = @(Get-ChildItem -LiteralPath $legacy -File | ForEach-Object Name)
    $collisions = @($outerRootFiles | Where-Object { $legacyRootFiles -contains $_ })
    $unexpectedCollisions = @($collisions | Where-Object {
        -not (Test-Path -LiteralPath (Join-Path $backup $_) -PathType Leaf) })
    if ($unexpectedCollisions.Count -gt 0) {
        throw "Every legacy root collision must have an authenticated backup: $unexpectedCollisions"
    }
    [ordered]@{
        sourceVersion = "1.12.4.0"
        files = $backupFiles
        allowedRootCollisions = $collisions
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $backup "manifest.json") -Encoding utf8

    $outer = & (Join-Path $PSScriptRoot "publish-generation.ps1") `
        -ReleaseId $ReleaseId -OutputRoot (Join-Path $root "outer") `
        -AppSource $AppSource -KeeperSource $KeeperSource -OwnerSource $OwnerSource `
        -AdditionalPayloadDirectory $additional
    Write-Output $outer
}
catch {
    if (Test-Path -LiteralPath $staging) {
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
    }
    throw
}
