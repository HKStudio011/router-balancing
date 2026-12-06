using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using RouterBalancing.Core.Update;
using RouterBalancing.LegacyMigrationBootstrap;
using router_balancing.Services;
using static router_balancing_test.Update.LegacyReleasedUpdateAcceptanceTests;
using static router_balancing_test.Update.LegacyUpdateDownloadDriverTests;

namespace router_balancing_test.Update;

/// <summary>Acceptance bằng released downloader/updater và production-signed v1.13.5 asset.</summary>
[SupportedOSPlatform("windows")]
public sealed class LegacyProductionReleaseAcceptanceTests
{
    [Fact(Explicit = true)]
    public async Task V1135_ProductionDownload_MigratesAndStableLaunches()
    {
        if (IsElevated()) Assert.Skip("Production acceptance requires an unelevated process.");
        using var fixture = new LegacyReleasedFixture();
        ProductionDownload? download = null;
        try
        {
            download = await DownloadProductionAsync(fixture, "v1.13.5");
            var port = FreePort();
            var updaterExit = await RunLegacyUpdaterAsync(fixture, PackageSignatureVerifier.ReleasePublicKeyBase64,
                download.LegacyBinaries, download.ZipPath, port);
            Assert.Equal(0, updaterExit);
            var committed = await WaitOutcomeAsync(fixture.StateDirectory);
            Assert.Equal("Committed", committed.State);
            Assert.Equal("1.13.5-legacy", committed.ReleaseId);
            Assert.True(committed.AppProcessId > 0);
            TrackRootProcesses(fixture);
            await WaitForHealthAsync(port);

            var generation = Path.Combine(fixture.InstallRoot, "Generations", "1.13.5-legacy");
            var appExe = GetItemPath(generation, "App/router-balancing.exe");
            Assert.Equal("1.13.5.0", FileVersionInfo.GetVersionInfo(appExe).FileVersion);
            Assert.StartsWith("1.13.5", FileVersionInfo.GetVersionInfo(appExe).ProductVersion);
            Assert.Equal("1.13.5.0", System.Reflection.AssemblyName.GetAssemblyName(
                Path.Combine(generation, "App", "router-balancing.dll")).Version?.ToString());
            using (var appControl = CreateIsolatedAppControl(fixture))
            {
                var status = await appControl.GetStatusAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal("1.13.5-legacy", status.ReleaseId);
                Assert.True(status.DispatchAllowed);
            }

            await StopProcessAsync(committed.AppProcessId!.Value);
            await WaitForHealthAsync(port);
            var ownerCount = CountProcessesUnder(Path.Combine(generation, "Owner"));
            var stableStart = fixture.CreateProcess(Path.Combine(fixture.InstallRoot, "router-balancing.exe"));
            stableStart.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = PackageSignatureVerifier.ReleasePublicKeyBase64;
            stableStart.Environment["ROUTER_BALANCING_LEGACY_MIGRATION_PORT"] = port.ToString();
            using var stable = Process.Start(stableStart) ?? throw new InvalidOperationException("Cannot start stable bootstrapper.");
            fixture.Track(stable);
            await stable.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Equal(0, stable.ExitCode);
            var stableOutcome = await WaitOutcomeAsync(fixture.StateDirectory);
            Assert.Equal("Committed", stableOutcome.State);
            Assert.NotEqual(committed.AppProcessId, stableOutcome.AppProcessId);
            Assert.Equal(ownerCount, CountProcessesUnder(Path.Combine(generation, "Owner")));
            await StopProcessAsync(stableOutcome.AppProcessId!.Value);
        }
        finally
        {
            TrackRootProcesses(fixture);
            CopyEvidence(fixture, "success", download);
        }
    }

    [Fact(Explicit = true)]
    public async Task V1135_ReleasedInstallUpdateAsync_StartsUpdatedApp()
    {
        if (IsElevated()) Assert.Skip("Production install acceptance requires an unelevated process.");
        using var fixture = new LegacyReleasedFixture();
        ProductionDownload? download = null;
        try
        {
            var port = FreePort();
            download = await DownloadProductionAsync(fixture, "v1.13.5", install: true, migrationPort: port);
            Assert.True(download.InstallStarted);
            var committed = await WaitOutcomeAsync(fixture.StateDirectory);
            Assert.Equal("Committed", committed.State);
            Assert.Equal("1.13.5-legacy", committed.ReleaseId);
            Assert.True(committed.AppProcessId > 0);
            TrackRootProcesses(fixture);
            await WaitForHealthAsync(port);
            var generation = committed.GenerationDirectory!;
            var appExe = GetItemPath(generation, "App/router-balancing.exe");
            Assert.Equal("1.13.5.0", FileVersionInfo.GetVersionInfo(appExe).FileVersion);
            using var app = Process.GetProcessById(committed.AppProcessId!.Value);
            Assert.False(app.HasExited);
            using (var appControl = CreateIsolatedAppControl(fixture))
            {
                var status = await appControl.GetStatusAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal("1.13.5-legacy", status.ReleaseId);
                Assert.True(status.DispatchAllowed);
            }
            await StopProcessAsync(committed.AppProcessId.Value);
        }
        finally
        {
            TrackRootProcesses(fixture);
            CopyEvidence(fixture, "service-install", download);
        }
    }

    [Fact(Explicit = true)]
    public async Task V1135_InstallUpdateAsync_MissingCommittedGeneration_RecoversAndStarts()
    {
        if (IsElevated()) Assert.Skip("Stale-state install acceptance requires an unelevated process.");
        using var fixture = new LegacyReleasedFixture();
        ProductionDownload? download = null;
        try
        {
            var staleGeneration = Path.Combine(fixture.Root, "legacy install", "Generations", "1.13.0-legacy");
            WriteStaleLaunchRecord(fixture, staleGeneration);
            var port = FreePort();
            download = await DownloadProductionAsync(fixture, "v1.13.5", install: true, migrationPort: port);
            Assert.True(download.InstallStarted);
            var committed = await WaitOutcomeAsync(fixture.StateDirectory);
            Assert.Equal("Committed", committed.State);
            Assert.Equal("1.13.5-legacy", committed.ReleaseId);
            TrackRootProcesses(fixture);
            await WaitForHealthAsync(port);
            var appExe = GetItemPath(committed.GenerationDirectory!, "App/router-balancing.exe");
            Assert.Equal("1.13.5.0", FileVersionInfo.GetVersionInfo(appExe).FileVersion);
            using var app = Process.GetProcessById(committed.AppProcessId!.Value);
            Assert.False(app.HasExited);
            using (var appControl = CreateIsolatedAppControl(fixture))
            {
                var status = await appControl.GetStatusAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal("1.13.5-legacy", status.ReleaseId);
                Assert.True(status.DispatchAllowed);
            }
            var quarantine = Assert.Single(Directory.GetDirectories(Path.Combine(
                fixture.StateDirectory, "legacy-rollback-state")));
            Assert.Contains("1.13.0-legacy", File.ReadAllText(Path.Combine(
                quarantine, "current-generation.json")));
            await StopProcessAsync(committed.AppProcessId.Value);
        }
        finally
        {
            TrackRootProcesses(fixture);
            CopyEvidence(fixture, "stale-state", download);
        }
    }

    private static void WriteStaleLaunchRecord(LegacyReleasedFixture fixture, string generation)
    {
        var record = new
        {
            ownerExecutablePath = Path.Combine(generation, "Owner", "RouterBalancing.SocketOwner.exe"),
            generationDirectory = generation,
            packagePath = Path.Combine(fixture.InstallRoot, "Generations", "packages", "old.zip"),
            signaturePath = Path.Combine(fixture.InstallRoot, "Generations", "packages", "old.zip.sig"),
            publicKeyBase64 = "old-key",
            port = 5280,
            roleDirectory = Path.Combine(fixture.StateDirectory, "runtime"),
        };
        File.WriteAllText(Path.Combine(fixture.StateDirectory, "owner-launch.json"), JsonSerializer.Serialize(record));
        File.WriteAllText(Path.Combine(fixture.StateDirectory, "current-generation.json"), JsonSerializer.Serialize(new
        {
            releaseId = Path.GetFileName(generation),
            generationDirectory = generation,
        }));
    }

    [Fact(Explicit = true)]
    public async Task V1135_ProductionDownload_OwnerFailure_RollsBackAndStartsLegacy()
    {
        if (IsElevated()) Assert.Skip("Production rollback acceptance requires an unelevated process.");
        using var fixture = new LegacyReleasedFixture();
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        ProductionDownload? download = null;
        try
        {
            download = await DownloadProductionAsync(fixture, "v1.13.5");
            await RunLegacyUpdaterAsync(fixture, PackageSignatureVerifier.ReleasePublicKeyBase64,
                download.LegacyBinaries, download.ZipPath, port);

            var outcome = await WaitOutcomeAsync(fixture.StateDirectory, "RolledBack");
            AssertLegacyHashes(fixture, download.LegacyBinaries);
            Assert.True(outcome.LegacyProcessId > 0);
            using var legacy = Process.GetProcessById(outcome.LegacyProcessId!.Value);
            Assert.False(legacy.HasExited);
            await LegacyProcessReadiness.WaitAsync(legacy, TimeSpan.FromSeconds(15), CancellationToken.None);
            Assert.False(File.Exists(Path.Combine(fixture.StateDirectory, "owner-launch.json")));
            Assert.False(File.Exists(Path.Combine(fixture.StateDirectory, "current-generation.json")));
            await StopProcessAsync(outcome.LegacyProcessId.Value);
        }
        finally
        {
            listener.Stop();
            TrackRootProcesses(fixture);
            CopyEvidence(fixture, "rollback", download);
        }
    }

    private static OwnerControlClientFactory CreateIsolatedAppControl(LegacyReleasedFixture fixture)
    {
        var previousState = Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY");
        var previousAppData = Environment.GetEnvironmentVariable("APPDATA");
        var previousLocal = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        try
        {
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", fixture.StateDirectory);
            Environment.SetEnvironmentVariable("APPDATA", fixture.AppDataDirectory);
            Environment.SetEnvironmentVariable("LOCALAPPDATA", fixture.LocalAppDataDirectory);
            return new OwnerControlClientFactory();
        }
        finally
        {
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", previousState);
            Environment.SetEnvironmentVariable("APPDATA", previousAppData);
            Environment.SetEnvironmentVariable("LOCALAPPDATA", previousLocal);
        }
    }

    private static string GetItemPath(string root, string relative) => Path.Combine(root,
        relative.Replace('/', Path.DirectorySeparatorChar));

    private static void CopyEvidence(LegacyReleasedFixture fixture, string scenario, ProductionDownload? download)
    {
        var evidenceRoot = Environment.GetEnvironmentVariable("ROUTER_BALANCING_ACCEPTANCE_EVIDENCE");
        if (string.IsNullOrWhiteSpace(evidenceRoot)) return;
        var destination = Path.Combine(evidenceRoot, scenario);
        Directory.CreateDirectory(destination);
        foreach (var path in Directory.EnumerateFiles(fixture.StateDirectory, "*", SearchOption.TopDirectoryOnly)
                     .Where(path => Path.GetExtension(path) is ".log" or ".json" or ".txt"))
        {
            File.Copy(path, Path.Combine(destination, Path.GetFileName(path)), overwrite: true);
        }
        var outcomePath = Path.Combine(fixture.StateDirectory, "legacy-bootstrap-result.json");
        File.WriteAllText(Path.Combine(destination, "summary.json"), JsonSerializer.Serialize(new
        {
            releaseTag = "v1.13.5",
            downloadLength = download?.Length,
            downloadSha256 = download?.Sha256,
            outcome = File.Exists(outcomePath)
                ? (JsonElement?)JsonDocument.Parse(File.ReadAllText(outcomePath)).RootElement.Clone()
                : null,
        }));
    }
}
