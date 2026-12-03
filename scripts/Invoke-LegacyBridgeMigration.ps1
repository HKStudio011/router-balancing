[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PackagePath,
    [Parameter(Mandatory = $true)][string]$SignaturePath,
    [string]$PublicKeyBase64 = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEcI9ZZi0rhTQuTeJGbueLkI7wRmp5GO0WZYNxZy/43krgXMWB92VH+aNyixgq4lP6TTmiqU+03saoK2jygeBMnA==",
    [string]$InstallRoot = $PSScriptRoot,
    [string]$StateDirectory = $(if ($env:ROUTER_BALANCING_DATA_DIRECTORY) {
        $env:ROUTER_BALANCING_DATA_DIRECTORY
    } else {
        Join-Path $env:APPDATA "router-balancing"
    }),
    [int]$ParentProcessId = 99999999,
    [int]$Port = 0,
    [switch]$ValidateOnly
)

$ErrorActionPreference = "Stop"
try {
    $zip = [IO.Path]::GetFullPath($PackagePath)
    $signature = [IO.Path]::GetFullPath($SignaturePath)
    if (-not (Test-Path -LiteralPath $zip -PathType Leaf)) { throw "Bridge package is missing." }
    if (-not (Test-Path -LiteralPath $signature -PathType Leaf)) { throw "Bridge package signature is missing." }

    $ecdsa = [System.Security.Cryptography.ECDsa]::Create()
    try {
        $key = [Convert]::FromBase64String($PublicKeyBase64)
        $read = 0
        $ecdsa.ImportSubjectPublicKeyInfo($key, [ref]$read)
        if ($read -ne $key.Length) { throw "Signature public key is invalid." }
        $hash = [System.Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes($zip))
        $signatureBytes = [Convert]::FromBase64String((Get-Content -LiteralPath $signature -Raw).Trim())
        if (-not $ecdsa.VerifyHash($hash, $signatureBytes)) { throw "Signature validation failed." }
    }
    finally {
        $ecdsa.Dispose()
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $entries = @($archive.Entries | ForEach-Object FullName)
        $required = @(
            "router-balancing.exe",
            "router-balancing.runtimeconfig.json",
            "hostfxr.dll",
            "bundle.json",
            "LegacyMigration/package.zip",
            "LegacyMigration/package.zip.sig",
            "LegacyMigration/metadata.json"
        )
        foreach ($relative in $required) {
            if ($entries -notcontains $relative) {
                throw "Legacy bridge package is required; generation-only package is not supported."
            }
        }
    }
    finally {
        $archive.Dispose()
    }

    if ($ValidateOnly) { exit 0 }

    $root = [IO.Path]::GetFullPath($InstallRoot)
    $legacyExe = Join-Path $root "router-balancing.exe"
    if ((Get-Item -LiteralPath $legacyExe).VersionInfo.FileVersion -ne "1.12.4.0") {
        throw "Manual fallback requires released v1.12.4."
    }
    $shadow = Join-Path $StateDirectory "updater-shadow"
    if (Test-Path -LiteralPath $shadow) { Remove-Item -LiteralPath $shadow -Recurse -Force }
    New-Item -ItemType Directory -Path $shadow -Force | Out-Null
    Get-ChildItem -LiteralPath $root -File | Copy-Item -Destination $shadow
    $updater = Join-Path $shadow "RouterBalancing.Updater.exe"
    if (-not (Test-Path -LiteralPath $updater -PathType Leaf)) { throw "Released updater is missing." }

    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $updater
    $start.WorkingDirectory = $shadow
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = $StateDirectory
    $start.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = $PublicKeyBase64
    if ($Port -gt 0) { $start.Environment["ROUTER_BALANCING_LEGACY_MIGRATION_PORT"] = [string]$Port }
    foreach ($argument in @("--zip", $zip, "--pid", [string]$ParentProcessId, "--app-dir", $root)) {
        $start.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::Start($start)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) { throw "Legacy updater failed: $($stderr.GetAwaiter().GetResult())" }
    exit 0
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
