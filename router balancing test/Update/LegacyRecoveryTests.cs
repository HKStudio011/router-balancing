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
    public async Task RecoveryScript_ValidBackup_RestoresHashesAndQuarantinesGenerationalState()
    {
        WriteBackupManifest();
        var runtime = Directory.CreateDirectory(Path.Combine(_state, "runtime")).FullName;
        File.WriteAllText(Path.Combine(_state, "owner-launch.json"), "stale-launch");
        File.WriteAllText(Path.Combine(_state, "current-generation.json"), "stale-generation");
        File.WriteAllText(Path.Combine(runtime, "owner-epoch"), "stale-epoch");
        File.WriteAllText(Path.Combine(runtime, "ui-owner.json"), "stale-ui");
        File.WriteAllText(Path.Combine(runtime, "updater-owner.json"), "stale-updater");
        File.WriteAllText(Path.Combine(_state, "router-balancing.db"), "user-database");

        var result = await RunRecovery();

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Equal("legacy-app", File.ReadAllText(Path.Combine(_root, "router-balancing.exe")));
        Assert.Equal("legacy-deps", File.ReadAllText(Path.Combine(_root, "router-balancing.deps.json")));
        Assert.Equal("legacy-config", File.ReadAllText(Path.Combine(_root, "router-balancing.runtimeconfig.json")));
        Assert.Equal("legacy-host", File.ReadAllText(Path.Combine(_root, "hostfxr.dll")));
        var outcome = JsonDocument.Parse(File.ReadAllText(Path.Combine(_state, "legacy-recovery-result.json")));
        Assert.Equal("FilesRestored", outcome.RootElement.GetProperty("state").GetString());
        Assert.Equal(0, outcome.RootElement.GetProperty("processExitCode").GetInt32());
        Assert.False(File.Exists(Path.Combine(_state, "owner-launch.json")));
        Assert.False(File.Exists(Path.Combine(_state, "current-generation.json")));
        Assert.False(File.Exists(Path.Combine(runtime, "owner-epoch")));
        Assert.False(File.Exists(Path.Combine(runtime, "ui-owner.json")));
        Assert.False(File.Exists(Path.Combine(runtime, "updater-owner.json")));
        var quarantineRoot = Directory.CreateDirectory(Path.Combine(_state, "legacy-rollback-state")).FullName;
        var quarantine = Assert.Single(Directory.GetDirectories(quarantineRoot));
        Assert.Equal("stale-launch", File.ReadAllText(Path.Combine(quarantine, "owner-launch.json")));
        Assert.Equal("stale-generation", File.ReadAllText(Path.Combine(quarantine, "current-generation.json")));
        Assert.Equal("stale-epoch", File.ReadAllText(Path.Combine(quarantine, "runtime", "owner-epoch")));
        Assert.Equal("stale-ui", File.ReadAllText(Path.Combine(quarantine, "runtime", "ui-owner.json")));
        Assert.Equal("stale-updater", File.ReadAllText(Path.Combine(quarantine, "runtime", "updater-owner.json")));
        Assert.Equal("user-database", File.ReadAllText(Path.Combine(_state, "router-balancing.db")));
    }

    [Fact]
    public async Task RecoveryScript_LaunchedLegacy_WaitsForHealthAndPropagatesStateDirectory()
    {
        await WriteHealthyBackupManifestAsync();
        int? legacyPid = null;
        try
        {
            var result = await RunRecovery(launch: true);

            var outcomeText = File.ReadAllText(Path.Combine(_state, "legacy-recovery-result.json"));
            var statusEvidence = Path.Combine(_state, "legacy-dashboard-status.txt");
            var status = File.Exists(statusEvidence) ? File.ReadAllText(statusEvidence) : "missing-status";
            Assert.True(result.ExitCode == 0, $"{result.Error}\n{outcomeText}\nFixtureStatus={status}");
            var outcome = JsonDocument.Parse(outcomeText);
            Assert.Equal("RolledBack", outcome.RootElement.GetProperty("state").GetString());
            legacyPid = outcome.RootElement.GetProperty("legacyProcessId").GetInt32();
            Assert.True(File.Exists(Path.Combine(_state, "legacy-health.port")),
                "Recovery phải chờ health listener thay vì báo RolledBack ngay sau Process.Start.");
            Assert.Equal(Path.GetFullPath(_state), File.ReadAllText(Path.Combine(_state, "legacy-state-directory.txt")));
            using var legacy = Process.GetProcessById(legacyPid.Value);
            Assert.False(legacy.HasExited);
        }
        finally
        {
            if (legacyPid is not null)
            {
                try
                {
                    using var legacy = Process.GetProcessById(legacyPid.Value);
                    if (!legacy.HasExited) legacy.Kill(entireProcessTree: true);
                    await legacy.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (ArgumentException) { }
            }
        }
    }

    [Theory]
    [InlineData("Loading...")]
    [InlineData("Dashboard\nStatus\nStopped\nLive Trace\nrunning")]
    public async Task RecoveryScript_WhenDashboardIsNotReady_ReturnsRecoveryRequiredWithoutRolledBack(
        string dashboardBody)
    {
        await WriteHealthyBackupManifestAsync();
        int? legacyPid = null;
        try
        {
            var result = await RunRecovery(launch: true, dashboardBody: dashboardBody);

            Assert.Equal(1, result.ExitCode);
            var outcome = JsonDocument.Parse(File.ReadAllText(Path.Combine(_state, "legacy-recovery-result.json")));
            Assert.Equal("RecoveryRequired", outcome.RootElement.GetProperty("state").GetString());
            if (outcome.RootElement.TryGetProperty("legacyProcessId", out var pid)
                && pid.ValueKind == JsonValueKind.Number)
                legacyPid = pid.GetInt32();
        }
        finally
        {
            if (legacyPid is not null)
            {
                try
                {
                    using var legacy = Process.GetProcessById(legacyPid.Value);
                    if (!legacy.HasExited) legacy.Kill(entireProcessTree: true);
                    await legacy.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (ArgumentException) { }
            }
        }
    }

    [Fact]
    public async Task RecoveryScript_WhenDevToolsDoesNotRespond_ReturnsRecoveryRequiredWithinDeadline()
    {
        await WriteHealthyBackupManifestAsync();
        int? legacyPid = null;
        try
        {
            var result = await RunRecovery(launch: true, dashboardHang: true);

            Assert.Equal(1, result.ExitCode);
            var outcomeText = File.ReadAllText(Path.Combine(_state, "legacy-recovery-result.json"));
            var outcome = JsonDocument.Parse(outcomeText);
            Assert.Equal("RecoveryRequired", outcome.RootElement.GetProperty("state").GetString());
            Assert.Contains("Dashboard was not ready before the readiness deadline",
                outcome.RootElement.GetProperty("error").GetString());
            Assert.True(File.Exists(Path.Combine(_state, "legacy-cdp-hang.entered")), outcomeText);
            if (outcome.RootElement.TryGetProperty("legacyProcessId", out var pid)
                && pid.ValueKind == JsonValueKind.Number)
                legacyPid = pid.GetInt32();
        }
        finally
        {
            if (legacyPid is not null)
            {
                try
                {
                    using var legacy = Process.GetProcessById(legacyPid.Value);
                    if (!legacy.HasExited) legacy.Kill(entireProcessTree: true);
                    await legacy.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (ArgumentException) { }
            }
        }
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

    private async Task<PowerShellResult> RunRecovery(bool launch = false, string? dashboardBody = null,
        bool dashboardHang = false)
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "scripts", "LegacyRecovery.ps1"));
        var start = new ProcessStartInfo
        {
            FileName = "pwsh",
            UseShellExecute = false,
            RedirectStandardOutput = !launch,
            RedirectStandardError = !launch,
        };
        if (launch) start.Environment["ROUTER_BALANCING_READINESS_TIMEOUT_SECONDS"] = "15";
        if (dashboardBody is not null || dashboardHang)
            start.Environment["ROUTER_BALANCING_READINESS_TIMEOUT_SECONDS"] = "5";
        if (dashboardBody is not null)
            start.Environment["ROUTER_BALANCING_TEST_DASHBOARD_BODY"] = dashboardBody;
        if (dashboardHang) start.Environment["ROUTER_BALANCING_TEST_CDP_HANG"] = "true";
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(script);
        start.ArgumentList.Add("-InstallRoot");
        start.ArgumentList.Add(_root);
        start.ArgumentList.Add("-StateDirectory");
        start.ArgumentList.Add(_state);
        if (!launch) start.ArgumentList.Add("-NoLaunch");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start pwsh.");
        var output = new System.Text.StringBuilder();
        var error = new System.Text.StringBuilder();
        if (!launch)
        {
            process.OutputDataReceived += (_, args) => { if (args.Data is not null) output.AppendLine(args.Data); };
            process.ErrorDataReceived += (_, args) => { if (args.Data is not null) error.AppendLine(args.Data); };
            process.EnableRaisingEvents = true;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(dashboardHang ? 45 : 120));
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            throw;
        }
        return new PowerShellResult(process.ExitCode, output.ToString(), error.ToString());
    }

    private async Task WriteHealthyBackupManifestAsync()
    {
        var repositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var project = Path.Combine(repositoryRoot, "router balancing test", "Fixtures", "LegacyHealthApp",
            "LegacyHealthApp.csproj");
        var backup = Path.Combine(_root, "LegacyBackup", "v1.12.4");
        Directory.CreateDirectory(backup);
        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = repositoryRoot,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("build");
        start.ArgumentList.Add(project);
        start.ArgumentList.Add("--output");
        start.ArgumentList.Add(backup);
        start.ArgumentList.Add("-p:BaseIntermediateOutputPath=" + Path.Combine(backup, "obj") + Path.DirectorySeparatorChar);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot build legacy health fixture.");
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
        Assert.True(process.ExitCode == 0, $"Legacy health fixture build exited with {process.ExitCode}.");

        var names = new[]
        {
            "router-balancing.exe", "router-balancing.dll",
            "router-balancing.deps.json", "router-balancing.runtimeconfig.json",
        };
        var files = names.Select(name => new
        {
            path = name,
            sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(backup, name)))).ToLowerInvariant(),
            length = new FileInfo(Path.Combine(backup, name)).Length,
        }).ToArray();
        foreach (var name in names) File.WriteAllText(Path.Combine(_root, name), "bootstrapper");
        File.WriteAllText(Path.Combine(backup, "manifest.json"), JsonSerializer.Serialize(new
        {
            sourceVersion = "1.12.4.0",
            files,
        }));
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
        var prefix = _root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.MainModule?.FileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true
                    && !process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(30_000);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
                or System.ComponentModel.Win32Exception)
            {
                // Process đã exit hoặc không đọc được metadata; không mở rộng cleanup ngoài root.
            }
            finally
            {
                process.Dispose();
            }
        }
        for (var attempt = 0; attempt < 20 && Directory.Exists(_root); attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 19) throw;
                Thread.Sleep(250);
            }
        }
    }
}
