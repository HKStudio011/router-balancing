using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace router_balancing_test.Update;

public sealed class LegacyRecoveryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-recovery-").FullName;
    private readonly string _state;

    public LegacyRecoveryTests()
    {
        _state = Path.Combine(_root, "state");
        Directory.CreateDirectory(_state);
    }

    [Fact]
    public async Task RecoveryScript_ValidBackup_RestoresEveryReleasedHash()
    {
        WriteBackupManifest();

        var result = await RunRecovery();

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Equal("legacy-app", File.ReadAllText(Path.Combine(_root, "router-balancing.exe")));
        Assert.Equal("legacy-deps", File.ReadAllText(Path.Combine(_root, "router-balancing.deps.json")));
        Assert.Equal("legacy-config", File.ReadAllText(Path.Combine(_root, "router-balancing.runtimeconfig.json")));
        Assert.Equal("legacy-host", File.ReadAllText(Path.Combine(_root, "hostfxr.dll")));
        var outcome = JsonDocument.Parse(File.ReadAllText(Path.Combine(_state, "legacy-recovery-result.json")));
        Assert.Equal("RolledBack", outcome.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task RecoveryScript_BackupTamper_DoesNotModifyRootAndReturnsRecoveryRequired()
    {
        WriteBackupManifest();
        File.WriteAllText(Path.Combine(_root, "LegacyBackup", "v1.12.4", "router-balancing.exe"), "tampered");
        var before = File.ReadAllText(Path.Combine(_root, "router-balancing.exe"));

        var result = await RunRecovery();

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(before, File.ReadAllText(Path.Combine(_root, "router-balancing.exe")));
        var outcome = JsonDocument.Parse(File.ReadAllText(Path.Combine(_state, "legacy-recovery-result.json")));
        Assert.Equal("RecoveryRequired", outcome.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task ManualFallback_ValidateOnly_AcceptsSignedBridgeAndRejectsGenerationOnly()
    {
        using var key = new TestSigningKey();
        var bridgeZip = CreatePackage(includeBridge: true);
        var signature = bridgeZip + ".sig";
        File.WriteAllText(signature, key.SignToBase64(File.ReadAllBytes(bridgeZip)));

        var accepted = await RunManualFallback(bridgeZip, signature, key.PublicKeyBase64);
        Assert.True(accepted.ExitCode == 0, accepted.Error);

        var generationOnly = CreatePackage(includeBridge: false);
        var generationSignature = generationOnly + ".sig";
        File.WriteAllText(generationSignature, key.SignToBase64(File.ReadAllBytes(generationOnly)));
        var rejected = await RunManualFallback(generationOnly, generationSignature, key.PublicKeyBase64);
        Assert.NotEqual(0, rejected.ExitCode);
        Assert.Contains("bridge", rejected.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ManualFallback_InvalidSignature_IsRejectedBeforeUpdaterLaunch()
    {
        using var key = new TestSigningKey();
        var bridgeZip = CreatePackage(includeBridge: true);
        var signature = bridgeZip + ".sig";
        File.WriteAllText(signature, key.SignToBase64(File.ReadAllBytes(bridgeZip)));
        File.AppendAllText(bridgeZip, "tamper");

        var result = await RunManualFallback(bridgeZip, signature, key.PublicKeyBase64);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("signature", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    private string CreatePackage(bool includeBridge)
    {
        var directory = Path.Combine(_root, includeBridge ? "bridge-package" : "generation-package");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "bundle.json"), "{}");
        if (includeBridge)
        {
            File.WriteAllText(Path.Combine(directory, "router-balancing.exe"), "bootstrapper");
            File.WriteAllText(Path.Combine(directory, "router-balancing.runtimeconfig.json"), "{}");
            File.WriteAllText(Path.Combine(directory, "hostfxr.dll"), "host");
            Directory.CreateDirectory(Path.Combine(directory, "LegacyMigration"));
            File.WriteAllText(Path.Combine(directory, "LegacyMigration", "package.zip"), "nested");
            File.WriteAllText(Path.Combine(directory, "LegacyMigration", "package.zip.sig"), "sig");
            File.WriteAllText(Path.Combine(directory, "LegacyMigration", "metadata.json"), "{}");
        }
        var zip = Path.Combine(_root, includeBridge ? "bridge.zip" : "generation.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(directory, zip);
        return zip;
    }

    private async Task<PowerShellResult> RunManualFallback(string zip, string signature, string publicKey)
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "scripts", "Invoke-LegacyBridgeMigration.ps1"));
        var start = new ProcessStartInfo
        {
            FileName = "pwsh",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(script);
        start.ArgumentList.Add("-PackagePath");
        start.ArgumentList.Add(zip);
        start.ArgumentList.Add("-SignaturePath");
        start.ArgumentList.Add(signature);
        start.ArgumentList.Add("-PublicKeyBase64");
        start.ArgumentList.Add(publicKey);
        start.ArgumentList.Add("-ValidateOnly");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start pwsh.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new PowerShellResult(process.ExitCode, await output, await error);
    }

    [Fact]
    public async Task RecoveryScript_OutcomePersistenceFailure_WritesRecoveryFallback()
    {
        WriteBackupManifest();
        Directory.CreateDirectory(Path.Combine(_state, "legacy-recovery-result.json"));

        var result = await RunRecovery();

        Assert.NotEqual(0, result.ExitCode);
        var fallback = File.ReadAllText(Path.Combine(_state, "legacy-recovery-fallback.log"));
        Assert.Contains("RecoveryRequired", fallback);
    }

    [Fact]
    public async Task ReleaseSignatureVerifier_ValidSignaturePassesAndTamperFails()
    {
        using var key = new TestSigningKey();
        var package = CreatePackage(includeBridge: true);
        var signature = package + ".sig";
        File.WriteAllText(signature, key.SignToBase64(File.ReadAllBytes(package)));
        var valid = await RunReleaseSignatureVerifier(package, signature, key.PublicKeyBase64);
        Assert.True(valid.ExitCode == 0, valid.Error);

        File.AppendAllText(package, "tamper");
        var invalid = await RunReleaseSignatureVerifier(package, signature, key.PublicKeyBase64);
        Assert.NotEqual(0, invalid.ExitCode);
    }

    private async Task<PowerShellResult> RunReleaseSignatureVerifier(string zip, string signature, string publicKey)
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "scripts", "Verify-ReleaseSignature.ps1"));
        var start = new ProcessStartInfo
        {
            FileName = "pwsh",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(script);
        start.ArgumentList.Add("-PackagePath");
        start.ArgumentList.Add(zip);
        start.ArgumentList.Add("-SignaturePath");
        start.ArgumentList.Add(signature);
        start.ArgumentList.Add("-PublicKeyBase64");
        start.ArgumentList.Add(publicKey);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start pwsh.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new PowerShellResult(process.ExitCode, await output, await error);
    }

    private async Task<PowerShellResult> RunRecovery()
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "scripts", "LegacyRecovery.ps1"));
        var start = new ProcessStartInfo
        {
            FileName = "pwsh",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(script);
        start.ArgumentList.Add("-InstallRoot");
        start.ArgumentList.Add(_root);
        start.ArgumentList.Add("-StateDirectory");
        start.ArgumentList.Add(_state);
        start.ArgumentList.Add("-NoLaunch");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start pwsh.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new PowerShellResult(process.ExitCode, await output, await error);
    }

    private void WriteBackupManifest()
    {
        var backup = Path.Combine(_root, "LegacyBackup", "v1.12.4");
        Directory.CreateDirectory(backup);
        var files = new List<object>();
        foreach (var pair in new Dictionary<string, string>
        {
            ["router-balancing.exe"] = "legacy-app",
            ["router-balancing.deps.json"] = "legacy-deps",
            ["router-balancing.runtimeconfig.json"] = "legacy-config",
            ["hostfxr.dll"] = "legacy-host",
        })
        {
            File.WriteAllText(Path.Combine(backup, pair.Key), pair.Value);
            File.WriteAllText(Path.Combine(_root, pair.Key), "bootstrapper");
            files.Add(new
            {
                path = pair.Key,
                sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(backup, pair.Key))))
                    .ToLowerInvariant(),
                length = pair.Value.Length,
            });
        }
        File.WriteAllText(Path.Combine(backup, "manifest.json"), JsonSerializer.Serialize(new
        {
            sourceVersion = "1.12.4.0",
            files,
            allowedRootCollisions = new[] { "router-balancing.exe", "router-balancing.runtimeconfig.json", "hostfxr.dll" },
        }));
    }

    private sealed record PowerShellResult(int ExitCode, string Output, string Error);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
