[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PackagePath,
    [Parameter(Mandatory = $true)][string]$SignaturePath,
    [string]$PublicKeyBase64 = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEcI9ZZi0rhTQuTeJGbueLkI7wRmp5GO0WZYNxZy/43krgXMWB92VH+aNyixgq4lP6TTmiqU+03saoK2jygeBMnA=="
)

$ErrorActionPreference = "Stop"
try {
    $ecdsa = [System.Security.Cryptography.ECDsa]::Create()
    try {
        $key = [Convert]::FromBase64String($PublicKeyBase64)
        $read = 0
        $ecdsa.ImportSubjectPublicKeyInfo($key, [ref]$read)
        if ($read -ne $key.Length) { throw "Release public key is invalid." }
        $hash = [System.Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes($PackagePath))
        $signature = [Convert]::FromBase64String((Get-Content -LiteralPath $SignaturePath -Raw).Trim())
        if (-not $ecdsa.VerifyHash($hash, $signature)) { throw "Release signature verification failed." }
    }
    finally {
        $ecdsa.Dispose()
    }
    exit 0
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
