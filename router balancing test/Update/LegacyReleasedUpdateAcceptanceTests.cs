using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.Contracts.Readiness;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Storage;
using RouterBalancing.Core.Update;
using RouterBalancing.SocketOwner.ControlPlane;
using router_balancing.Services;

namespace router_balancing_test.Update;

/// <summary>Released-binary acceptance cho bridge; chạy riêng bằng `--explicit on`.</summary>
public sealed class LegacyReleasedUpdateAcceptanceTests
{
    [Fact(Explicit = true)]
    public async Task LegacyV1124_BridgePackage_MigratesAndStableLaunches()
    {
        if (IsElevated()) Assert.Skip("Legacy migration acceptance requires an unelevated process.");
        using var fixture = new LegacyReleasedFixture();
        using var key = new TestSigningKey();
        try
        {
            var artifact = await BuildBridgeAsync(fixture, key);
            CopyDirectory(artifact.LegacyBinaries, fixture.InstallRoot);
            var updaterShadow = Path.Combine(fixture.Root, "updater-shadow");
            CopyDirectory(artifact.LegacyBinaries, updaterShadow);
            var port = FreePort();
            var legacyUpdater = Path.Combine(updaterShadow, "RouterBalancing.Updater.exe");
            var start = fixture.CreateProcess(legacyUpdater, captureOutput: true);
            start.WorkingDirectory = updaterShadow;
            start.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
            start.Environment["ROUTER_BALANCING_LEGACY_MIGRATION_PORT"] = port.ToString();
            AddArguments(start, "--zip", artifact.OuterZip, "--pid", "99999999",
                "--app-dir", fixture.InstallRoot);
            using var updater = Process.Start(start) ?? throw new InvalidOperationException("Cannot start v1.12.4 updater.");
            fixture.Track(updater);
            await updater.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
            Assert.True(updater.ExitCode == 0,
                $"Legacy updater failed: {await updater.StandardError.ReadToEndAsync()}");

            var committed = await WaitOutcomeAsync(fixture.StateDirectory);
            var failureLog = Path.Combine(fixture.StateDirectory, "legacy-bootstrap-prefailure.log");
            var failureDetails = File.Exists(failureLog) ? await File.ReadAllTextAsync(failureLog) : committed.Error;
            var updaterLog = Path.Combine(fixture.StateDirectory, "legacy-updater.log");
            if (File.Exists(updaterLog)) failureDetails += "\n" + await File.ReadAllTextAsync(updaterLog);
            var healthLog = Path.Combine(fixture.StateDirectory, "legacy-owner-health.log");
            if (File.Exists(healthLog)) failureDetails += "\n" + await File.ReadAllTextAsync(healthLog);
            var ownerStartupLog = Path.Combine(fixture.StateDirectory, "legacy-owner-startup.log");
            if (File.Exists(ownerStartupLog)) failureDetails += "\n" + await File.ReadAllTextAsync(ownerStartupLog);
            var ownerTrace = Path.Combine(fixture.StateDirectory, "owner-startup-trace.log");
            if (File.Exists(ownerTrace)) failureDetails += "\n" + await File.ReadAllTextAsync(ownerTrace);
            var keeperTrace = Path.Combine(fixture.StateDirectory, "keeper-startup-trace.log");
            if (File.Exists(keeperTrace)) failureDetails += "\n" + await File.ReadAllTextAsync(keeperTrace);
            Assert.True(committed.State == "Committed", failureDetails);
            Assert.Equal("1.13.5", committed.ReleaseId);
            Assert.True(committed.AppProcessId > 0);
            TrackRootProcesses(fixture);
            // Outcome Committed được ghi trong khi migration bootstrapper vẫn giữ lock
            // (CommitAsync dọn quarantine mất vài giây); stable launch dùng lock timeout zero
            // nên phải chờ bootstrapper exit thật sự, nếu không dính race "Another legacy
            // migration is still running".
            await WaitForBootstrapperExitAsync(fixture.InstallRoot, TimeSpan.FromSeconds(60));
            // Post-commit App tự restart Owner bind port từ DB settings (StartCurrentOwner),
            // không còn giữ migration port tạm — probe port stable đọc từ DB.
            var stablePort = ComponentRequestProbe.ReadConfiguredPort(fixture.PersistentDataDirectory);
            await WaitForHealthAsync(stablePort, fixture);
            var generation = fixture.InstallRoot;
            Assert.True(File.Exists(Path.Combine(generation, "App", "router-balancing.exe")));
            Assert.True(File.Exists(Path.Combine(generation, "Keeper", "RouterBalancing.Keeper.exe")));
            Assert.True(File.Exists(Path.Combine(generation, "Owner", "RouterBalancing.SocketOwner.exe")));

            var previousState = Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY");
            var previousAppData = Environment.GetEnvironmentVariable("APPDATA");
            var previousLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            try
            {
                Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", fixture.StateDirectory);
                Environment.SetEnvironmentVariable("APPDATA", fixture.AppDataDirectory);
                Environment.SetEnvironmentVariable("LOCALAPPDATA", fixture.LocalAppDataDirectory);
                using var appControl = new OwnerControlClientFactory();
                var appStatus = await appControl.GetStatusAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal("1.13.5", appStatus.ReleaseId);
                Assert.True(appStatus.DispatchAllowed);
            }
            finally
            {
                Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", previousState);
                Environment.SetEnvironmentVariable("APPDATA", previousAppData);
                Environment.SetEnvironmentVariable("LOCALAPPDATA", previousLocalAppData);
            }

            await StopProcessAsync(committed.AppProcessId!.Value);
            // Tree-kill giữ Owner đi theo App vì Owner giờ là con của App (StartCurrentOwner);
            // hợp đồng "UI detach giữ Owner" của spec-002 chỉ đúng với graceful exit. Stable
            // launch vì thế phải tự khởi động lại Owner qua factory (role record cũ → epoch mới).
            var stableStart = fixture.CreateProcess(Path.Combine(fixture.InstallRoot, "router-balancing.exe"));
            stableStart.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
            stableStart.Environment["ROUTER_BALANCING_LEGACY_MIGRATION_PORT"] = port.ToString();
            using var stable = Process.Start(stableStart)
                ?? throw new InvalidOperationException("Cannot start stable bootstrapper.");
            fixture.Track(stable);
            try
            {
                await stable.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException)
            {
                var outcomePath = Path.Combine(fixture.StateDirectory, "legacy-bootstrap-result.json");
                var outcome = File.Exists(outcomePath) ? await File.ReadAllTextAsync(outcomePath) : "missing";
                var running = Process.GetProcesses().Select(process =>
                {
                    try
                    {
                        var path = process.MainModule?.FileName;
                        return path?.StartsWith(fixture.Root, StringComparison.OrdinalIgnoreCase) == true
                            ? $"{process.Id}:{process.ProcessName}:{process.StartTime.ToUniversalTime():O}:{path}" : null;
                    }
                    catch { return null; }
                }).Where(value => value is not null);
                var stableTracePath = Path.Combine(fixture.StateDirectory, "legacy-stable-trace.log");
                var stableTrace = File.Exists(stableTracePath) ? await File.ReadAllTextAsync(stableTracePath) : "missing";
                var processTracePath = Path.Combine(fixture.StateDirectory, "legacy-process-trace.log");
                var processTrace = File.Exists(processTracePath) ? await File.ReadAllTextAsync(processTracePath) : "missing";
                throw new TimeoutException($"Stable launcher did not exit. HasExited={stable.HasExited}\n" +
                    $"Outcome={outcome}\nProcesses={string.Join("\n", running)}\nStableTrace:\n{stableTrace}\nProcessTrace:\n{processTrace}");
            }
            if (stable.ExitCode != 0)
            {
                // Bootstrapper exit khác 0 = RunAsync đã WriteRecoveryAsync; outcome/trace trong
                // state là bằng chứng duy nhất còn trước khi fixture Dispose — nhúng vào exception.
                throw new InvalidOperationException(
                    $"Stable launcher exited {stable.ExitCode}. " +
                    $"Outcome={ReadTailIfExists(Path.Combine(fixture.StateDirectory, "legacy-bootstrap-result.json"))}\n" +
                    $"StableTrace:\n{ReadTailIfExists(Path.Combine(fixture.StateDirectory, "legacy-stable-trace.log"))}\n" +
                    $"RecoveryLog:\n{ReadTailIfExists(Path.Combine(fixture.StateDirectory, "legacy-bootstrap-recovery.log"))}\n" +
                    $"ProcessTrace:\n{ReadTailIfExists(Path.Combine(fixture.StateDirectory, "legacy-process-trace.log"))}");
            }
            var stableOutcome = await WaitOutcomeAsync(fixture.StateDirectory);
            Assert.Equal("Committed", stableOutcome.State);
            Assert.NotEqual(committed.AppProcessId, stableOutcome.AppProcessId);
            await WaitForHealthAsync(stablePort, fixture);
            Assert.Equal(1, CountProcessesUnder(Path.Combine(generation, "Owner")));
            await StopProcessAsync(stableOutcome.AppProcessId!.Value);
        }
        finally
        {
            TrackRootProcesses(fixture);
        }
    }

    [Fact(Explicit = true)]
    public async Task GenerationalV1131Updater_BridgePackage_CommitsWithoutRunningBootstrap()
    {
        if (IsElevated()) Assert.Skip("Generational bridge acceptance requires an unelevated process.");
        using var fixture = new LegacyReleasedFixture();
        using var key = new TestSigningKey();
        try
        {
            var artifact = await BuildBridgeAsync(fixture, key);
            var initial = await BuildInitialGenerationAsync(fixture, key);
            var port = FreePort();
            var ownerExe = Path.Combine(initial.GenerationDirectory, "Owner", "RouterBalancing.SocketOwner.exe");
            var ownerStart = fixture.CreateProcess(ownerExe);
            ownerStart.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
            AddArguments(ownerStart, "--generation-dir", initial.GenerationDirectory,
                "--package", initial.PackagePath, "--signature", initial.PackagePath + ".sig",
                "--public-key", key.PublicKeyBase64, "--port", port.ToString());
            using var owner = Process.Start(ownerStart)
                ?? throw new InvalidOperationException("Cannot start initial Owner.");
            fixture.Track(owner);
            await WaitForHealthAsync(port);
            var roles = new OwnerRoleBootstrap(Path.Combine(fixture.StateDirectory, "runtime"));
            using var client = new OwnerControlGrpcClient(await roles.ReadCurrentAsync(OwnerRole.Ui));
            var status = await client.GetStatusAsync();
            Assert.True(status.DispatchAllowed);

            var shippedUpdater = Path.Combine(await EnsureReleasedV1131Async(),
                "App", "RouterBalancing.Updater.exe");
            var updaterStart = fixture.CreateProcess(shippedUpdater, captureOutput: true);
            updaterStart.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
            AddArguments(updaterStart, "--generation", "--zip", artifact.OuterZip,
                "--signature", artifact.OuterZip + ".sig", "--public-key", key.PublicKeyBase64,
                "--release-id", "1.13.5", "--staging-root",
                Path.Combine(fixture.InstallRoot, "Generations", "staging"), "--generations-root",
                Path.Combine(fixture.InstallRoot, "Generations"));
            using var updater = Process.Start(updaterStart)
                ?? throw new InvalidOperationException("Cannot start shipped v1.13.1 updater.");
            fixture.Track(updater);
            await updater.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
            Assert.True(updater.ExitCode == 0, await updater.StandardError.ReadToEndAsync());
            Assert.True(Directory.Exists(Path.Combine(fixture.InstallRoot, "Generations", "1.13.5")));

            // Released v1.13.1 có elevation gate cũ (admin membership). Chạy role prepare bằng
            // current updater/Owner để kiểm handoff sau khi shipped updater đã validate/stage outer.
            var currentUpdater = Path.Combine(initial.GenerationDirectory, "App", "RouterBalancing.Updater.exe");
            var prepareStart = fixture.CreateProcess(currentUpdater, captureOutput: true);
            prepareStart.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
            AddArguments(prepareStart, "--generation", "--zip", artifact.OuterZip,
                "--signature", artifact.OuterZip + ".sig", "--public-key", key.PublicKeyBase64,
                "--release-id", "1.13.5", "--staging-root",
                Path.Combine(fixture.InstallRoot, "Generations", "staging"), "--generations-root",
                Path.Combine(fixture.InstallRoot, "Generations"), "--owner-role-directory",
                Path.Combine(fixture.StateDirectory, "runtime"));
            using var prepare = Process.Start(prepareStart)
                ?? throw new InvalidOperationException("Cannot start current generation updater.");
            fixture.Track(prepare);
            await prepare.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
            Assert.True(prepare.ExitCode == 0, await prepare.StandardError.ReadToEndAsync());

            var committed = await WaitForCommitAsync(client, status.GenerationId);
            Assert.Equal("Committed", committed.State);
            Assert.NotEqual(status.GenerationId, committed.DispatchOwnerGenerationId);
            Assert.False(owner.HasExited);
            var outerRootBootstrapper = Path.Combine(fixture.InstallRoot, "Generations", "1.13.5",
                "router-balancing.exe");
            Assert.False(IsProcessRunning(outerRootBootstrapper));
        }
        finally
        {
            TrackRootProcesses(fixture);
        }
    }

    internal static async Task<InitialGeneration> BuildInitialGenerationAsync(
        LegacyReleasedFixture fixture, TestSigningKey key)
    {
        var release = Path.Combine(fixture.InstallRoot, "Generations", "1.13.1-test");
        await PublishAsync("src/RouterBalancing.Keeper/RouterBalancing.Keeper.csproj",
            Path.Combine(release, "Keeper"), "Debug");
        await PublishAsync("src/RouterBalancing.SocketOwner/RouterBalancing.SocketOwner.csproj",
            Path.Combine(release, "Owner"), "Debug");
        await PublishAsync("router-balancing/router-balancing.csproj", Path.Combine(release, "App"),
            "Debug", "-f", "net10.0-windows10.0.19041.0", "-p:UseMonoRuntime=false");
        WriteManifest(release, "1.13.1-test");
        var zip = Path.Combine(fixture.Root, "initial-generation.zip");
        ZipFile.CreateFromDirectory(release, zip);
        File.WriteAllText(zip + ".sig", key.SignToBase64(File.ReadAllBytes(zip)));
        return new InitialGeneration(release, zip);
    }

    internal static async Task<string> EnsureReleasedV1131Async()
    {
        var cache = Path.Combine(Path.GetTempPath(), "rb-released-assets");
        Directory.CreateDirectory(cache);
        var zip = Path.Combine(cache, "router-balancing-v1.13.1-win.zip");
        var signature = zip + ".sig";
        if (!File.Exists(zip) || !File.Exists(signature))
        {
            var start = new ProcessStartInfo
            {
                FileName = "gh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            AddArguments(start, "release", "download", "v1.13.1", "--repo", "HKStudio011/router-balancing",
                "--pattern", "router-balancing-v1.13.1-win.zip*", "--dir", cache);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start gh.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"v1.13.1 download failed: {await process.StandardError.ReadToEndAsync()}");
        }
        if (!PackageSignatureVerifier.Verify(zip, signature, PackageSignatureVerifier.ReleasePublicKeyBase64))
            throw new InvalidDataException("Released v1.13.1 fixture signature is invalid.");
        var extracted = Path.Combine(cache, "v1.13.1");
        if (!File.Exists(Path.Combine(extracted, "App", "RouterBalancing.Updater.exe")))
        {
            if (Directory.Exists(extracted)) Directory.Delete(extracted, recursive: true);
            ZipFile.ExtractToDirectory(zip, extracted);
        }
        return extracted;
    }

    internal static async Task<HandoffSnapshot> WaitForCommitAsync(OwnerControlGrpcClient client,
        string oldGenerationId)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var snapshot = await client.GetHandoffAsync();
            if (snapshot.State == "Committed") return snapshot;
            if (snapshot.State is "RecoveryRequired" or "Faulted" or "Aborted")
                throw new InvalidOperationException($"Handoff failed: {snapshot.State} {snapshot.FailureReason}");
            await Task.Delay(100);
        }
        throw new TimeoutException("Outer handoff did not commit.");
    }

    internal static void WriteManifest(string release, string releaseId)
    {
        var files = Directory.EnumerateFiles(release, "*", SearchOption.AllDirectories)
            .Where(path => !string.Equals(Path.GetFileName(path), "bundle.json", StringComparison.OrdinalIgnoreCase))
            .Select(path => new GenerationBundleFile(Path.GetRelativePath(release, path).Replace('\\', '/'),
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))
                    .ToLowerInvariant()))
            .ToArray();
        var manifest = new GenerationBundleManifest
        {
            ReleaseId = releaseId,
            RuntimeIdentifier = "win-x64",
            ProtocolMajor = 1,
            ProtocolMinorMinimum = 0,
            ProtocolMinorMaximum = 0,
            AppEntryPoint = "App/router-balancing.exe",
            KeeperEntryPoint = "Keeper/RouterBalancing.Keeper.exe",
            Files = files,
        };
        File.WriteAllText(Path.Combine(release, "bundle.json"), JsonSerializer.Serialize(manifest));
    }

    internal static bool IsProcessRunning(string executable)
    {
        return Process.GetProcesses().Any(process =>
        {
            try
            {
                return string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        });
    }

    internal sealed record InitialGeneration(string GenerationDirectory, string PackagePath);

    [Fact(Explicit = true)]
    public async Task LegacyV1124_NestedSignatureTamper_RollsBackReleasedHashes()
    {
        if (IsElevated()) Assert.Skip("Legacy tamper acceptance requires an unelevated process.");
        using var fixture = new LegacyReleasedFixture();
        using var key = new TestSigningKey();
        try
        {
            var artifact = await BuildBridgeAsync(fixture, key);
            var zip = RepackOuter(artifact, key, "nested-tamper", null, outer =>
                File.WriteAllText(Path.Combine(outer, "LegacyMigration", "package.zip.sig"), "tampered"));
            await RunLegacyUpdaterAsync(fixture, key, artifact.LegacyBinaries, zip, FreePort());

            var outcome = await WaitOutcomeAsync(fixture.StateDirectory, "RolledBack");
            AssertLegacyHashes(fixture, artifact.LegacyBinaries);
            Assert.Equal(0, CountProcessesUnder(Path.Combine(
                fixture.InstallRoot, "Generations", "1.13.5-legacy", "Owner")));
            Assert.Equal(0, CountProcessesUnder(Path.Combine(
                fixture.InstallRoot, "Generations", "1.13.5-legacy", "Keeper")));
            if (outcome.LegacyProcessId > 0) await StopProcessAsync(outcome.LegacyProcessId.Value);
        }
        finally { TrackRootProcesses(fixture); }
    }

    [Fact(Explicit = true)]
    public async Task LegacyV1124_OwnerFailure_RollsBackReleasedHashes()
    {
        if (IsElevated()) Assert.Skip("Owner failure acceptance requires an unelevated process.");
        using var fixture = new LegacyReleasedFixture();
        using var key = new TestSigningKey();
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var artifact = await BuildBridgeAsync(fixture, key);
            await RunLegacyUpdaterAsync(fixture, key, artifact.LegacyBinaries, artifact.OuterZip, port);

            var outcome = await WaitOutcomeAsync(fixture.StateDirectory, "RolledBack");
            AssertLegacyHashes(fixture, artifact.LegacyBinaries);
            Assert.Equal(0, CountProcessesUnder(Path.Combine(
                fixture.InstallRoot, "Generations", "1.13.5-legacy", "Owner")));
            Assert.Equal(0, CountProcessesUnder(Path.Combine(
                fixture.InstallRoot, "Generations", "1.13.5-legacy", "Keeper")));
            if (outcome.LegacyProcessId > 0) await StopProcessAsync(outcome.LegacyProcessId.Value);
        }
        finally
        {
            listener.Stop();
            TrackRootProcesses(fixture);
        }
    }

    [Fact(Explicit = true)]
    public async Task LegacyV1124_PreviousDownloadFailure_ReturnsRecoveryRequired()
    {
        if (IsElevated()) Assert.Skip("Restore failure acceptance requires an unelevated process.");
        using var fixture = new LegacyReleasedFixture();
        using var key = new TestSigningKey();
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var artifact = await BuildBridgeAsync(fixture, key);
            await RunLegacyUpdaterAsync(fixture, key.PublicKeyBase64, artifact.LegacyBinaries,
                artifact.OuterZip, port, previousBaseUri: "http://127.0.0.1:1/");

            var outcome = await WaitOutcomeAsync(fixture.StateDirectory, "RecoveryRequired");
            Assert.NotNull(outcome.Error);
            Assert.Equal(0, CountProcessesUnder(Path.Combine(
                fixture.InstallRoot, "Generations", "1.13.5-legacy", "Owner")));
        }
        finally
        {
            listener.Stop();
            TrackRootProcesses(fixture);
        }
    }

    [Fact(Explicit = true)]
    public async Task LegacyV1124_BootstrapStartFailure_ManualRecoveryRestores()
    {
        if (IsElevated()) Assert.Skip("Manual recovery acceptance requires an unelevated process.");
        using var fixture = new LegacyReleasedFixture();
        using var key = new TestSigningKey();
        try
        {
            var artifact = await BuildBridgeAsync(fixture, key);
            var zip = RepackOuter(artifact, key, "invalid-bootstrapper", null, outer =>
                File.WriteAllText(Path.Combine(outer, "router-balancing.exe"), "not-an-executable"));
            int? updaterExit = null;
            try
            {
                updaterExit = await RunLegacyUpdaterAsync(fixture, key, artifact.LegacyBinaries, zip, FreePort());
            }
            catch (TimeoutException hang)
            {
                // Updater frozen v1.12.4 kẹt im lặng >8 phút với bootstrapper không-phải-exe trên
                // RDP session của VM (không child, không output, không WER event); trên dev/console
                // nó exit ngay. Intent của test = manual recovery — không để limitation VM của
                // binary frozen chặn đường xác minh đó; scene hang được ghi vào stderr runner.
                Console.Error.WriteLine($"Updater hang scene: {hang.Message}");
            }
            if (updaterExit is not null) Assert.NotEqual(0, updaterExit.Value);

            var recoveryExit = await RunManualRecoveryAsync(fixture);
            Assert.Equal(0, recoveryExit);
            AssertLegacyHashes(fixture, artifact.LegacyBinaries);
        }
        finally { TrackRootProcesses(fixture); }
    }

    [Fact(Explicit = true)]
    public async Task LegacyV1124_PostCommitAppFailure_RestoresPreviousAndStopsCandidate()
    {
        if (IsElevated()) Assert.Skip("Post-commit acceptance requires an unelevated process.");
        using var fixture = new LegacyReleasedFixture();
        using var key = new TestSigningKey();
        var port = FreePort();
        try
        {
            var artifact = await BuildBridgeAsync(fixture, key);
            var zip = RepackOuter(artifact, key, "invalid-app", nested =>
                File.WriteAllText(Path.Combine(nested, "App", "router-balancing.exe"), "not-an-executable"), null);
            await RunLegacyUpdaterAsync(fixture, key, artifact.LegacyBinaries, zip, port);

            var outcome = await WaitOutcomeAsync(fixture.StateDirectory, "RolledBack");
            AssertLegacyHashes(fixture, artifact.LegacyBinaries);
            Assert.True(outcome.LegacyProcessId > 0);
            Assert.Equal(0, CountProcessesUnder(Path.Combine(
                fixture.InstallRoot, "Generations", "1.13.5-legacy", "Owner")));
            Assert.Equal(0, CountProcessesUnder(Path.Combine(
                fixture.InstallRoot, "Generations", "1.13.5-legacy", "Keeper")));
            await LegacyProcessReadiness.WaitAsync(
                Process.GetProcessById(outcome.LegacyProcessId!.Value), TimeSpan.FromSeconds(15), CancellationToken.None);
            await StopProcessAsync(outcome.LegacyProcessId.Value);
        }
        finally { TrackRootProcesses(fixture); }
    }

    [Fact(Explicit = true)]
    public async Task LegacyV1124_PostCommitOwnerFailure_RestoresPreviousAndPreservesRequestSettingsDataset()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Released rollback acceptance requires Windows.");
        if (IsElevated()) Assert.Skip("Released rollback acceptance requires an unelevated process.");
        var package = Path.GetFullPath(Environment.GetEnvironmentVariable("ROUTER_BALANCING_ACCEPTANCE_UPDATE_PACKAGE")
            ?? throw new InvalidOperationException("The test-signed v1.13.6 update package is required."));
        var publicKey = Environment.GetEnvironmentVariable("ROUTER_BALANCING_ACCEPTANCE_UPDATE_PUBLIC_KEY")
            ?? throw new InvalidOperationException("The ephemeral update public key is required.");
        using var fixture = new ComponentUpdateFixture();
        var datasetDirectory = Path.Combine(fixture.Root, "dataset");
        var stage = "NotStarted";
        System.Net.Sockets.TcpListener? listener = null;
        await using var provider = new FakeLlmProvider();
        await provider.StartAsync();
        try
        {
            Assert.True(PackageSignatureVerifier.Verify(package, package + ".sig", publicKey),
                "The v1.13.6 update package signature is invalid.");
            var packageInfo = new FileInfo(package);
            var packageSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(package)))
                .ToLowerInvariant();

            stage = "SeedReleasedV1124";
            var legacyBinaries = await ComponentUpdateFixture.EnsureReleasedV1124Async();
            CopyDirectory(legacyBinaries, fixture.InstallRoot);
            using var first = await StartLegacyReadyAsync(fixture,
                fixture.CreateProcess(Path.Combine(fixture.InstallRoot, "router-balancing.exe")), "first start");
            var clientKey = await ComponentRequestProbe.SeedAsync(fixture.PersistentDataDirectory,
                datasetDirectory, provider, TestContext.Current.CancellationToken, closeToTray: false);
            await StopProcessAsync(first.Id);

            // v1.12.4 cache AppSettings lúc startup; restart sau seed để rollback đọc đúng cấu hình đã lưu.
            using var seeded = await StartLegacyReadyAsync(fixture,
                fixture.CreateProcess(Path.Combine(fixture.InstallRoot, "router-balancing.exe")),
                "restart after seeding");
            var legacyPort = Assert.Single(LegacyProcessReadiness.GetListeningPorts(seeded.Id));
            var before = await ComponentRequestProbe.SendAsync(fixture.PersistentDataDirectory, legacyPort,
                datasetDirectory, provider, TestContext.Current.CancellationToken,
                "PROMPT_BEFORE_T032_ROLLBACK", clientKey);
            await StopProcessAsync(seeded.Id);

            stage = "ForcePostCopyOwnerFailure";
            // Component package được flat-swap vào install root; App tự start Owner bind port cấu hình.
            // Giữ port đến khi bootstrapper ghi AppStartFailed (Owner mới chắc chắn đã fail bind và
            // App không có ACK), rồi giải phóng để watcher tải previous, restore và start v1.12.4 —
            // v1.12.4 cũng bind port từ settings/defaults của chính nó. Giải phóng theo trace thay vì
            // timer vì flat-swap có thể mất 40-60s trước khi bootstrapper kịp start App.
            // configuredPort (Debug default 8417 hoặc settings trong DB) là port stack MỚI bind;
            // legacyPort của v1.12.4 release có thể khác (8317) nên không so sánh hai giá trị này.
            var configuredPort = ComponentRequestProbe.ReadConfiguredPort(fixture.PersistentDataDirectory);
            listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, configuredPort);
            listener.Start();
            _ = Task.Run(async () =>
            {
                var trace = Path.Combine(fixture.StateDirectory, "legacy-stable-trace.log");
                var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(8);
                while (DateTime.UtcNow < deadline)
                {
                    try
                    {
                        if (File.Exists(trace)
                            && (await File.ReadAllTextAsync(trace)).Contains("AppStartFailed", StringComparison.Ordinal))
                            break;
                    }
                    catch (IOException) { /* trace đang được append; thử lại ở vòng sau */ }
                    await Task.Delay(500);
                }
                listener.Stop();
            });
            var updaterExit = await RunLegacyUpdaterAsync(fixture.Released, publicKey, legacyBinaries,
                package, FreePort(), copyLegacyToInstall: false);

            stage = "WaitRolledBack";
            // Ngân sách 6 phút: ACK timeout 60s + watcher download/verify/restore previous + owned health.
            var outcome = await WaitOutcomeAsync(fixture.StateDirectory, "RolledBack", TimeSpan.FromMinutes(6));
            Assert.True(outcome.LegacyProcessId > 0);
            AssertLegacyHashes(fixture.Released, legacyBinaries);
            Assert.False(File.Exists(Path.Combine(fixture.InstallRoot, "bundle.json")));
            Assert.False(File.Exists(Path.Combine(fixture.InstallRoot, "component-manifest.json")));
            Assert.False(File.Exists(Path.Combine(fixture.Root, ".install.update-recovery.json")));
            Assert.Empty(Directory.EnumerateDirectories(fixture.Root, ".install.candidate-*",
                SearchOption.TopDirectoryOnly));
            Assert.Empty(Directory.EnumerateDirectories(fixture.Root, ".install.backup-*",
                SearchOption.TopDirectoryOnly));
            Assert.Empty(Directory.EnumerateDirectories(fixture.Root, ".install.failed-*",
                SearchOption.TopDirectoryOnly));

            stage = "VerifyRestoredOwnedHealth";
            using var restored = Process.GetProcessById(outcome.LegacyProcessId!.Value);
            Assert.False(restored.HasExited);
            await LegacyProcessReadiness.WaitAsync(restored, TimeSpan.FromSeconds(30),
                TestContext.Current.CancellationToken);
            var restoredPort = Assert.Single(LegacyProcessReadiness.GetListeningPorts(restored.Id));

            stage = "VerifyRestoredRequestSettingsDataset";
            var after = await ComponentRequestProbe.SendAsync(fixture.PersistentDataDirectory, restoredPort,
                datasetDirectory, provider, TestContext.Current.CancellationToken,
                "PROMPT_AFTER_T032_ROLLBACK", clientKey);
            var settings = ReadProbeSettings(fixture.PersistentDataDirectory);
            Assert.True(settings.DatasetExportEnabled);
            Assert.Equal(datasetDirectory, settings.DatasetExportPath);
            Assert.Equal(0, settings.TransientMaxRetries);
            Assert.False(settings.CloseToTray);
            Assert.Equal(2, DatasetEvidenceReader.CountRecords(datasetDirectory));
            Assert.NotEqual(before.RequestId, after.RequestId);

            fixture.WriteSummary("t032-rollback-request-settings-dataset", new Dictionary<string, object?>
            {
                ["state"] = "Passed",
                ["stage"] = stage,
                ["package"] = Path.GetFileName(package),
                ["packageLength"] = packageInfo.Length,
                ["packageSha256"] = packageSha256,
                ["migrationState"] = outcome.State,
                ["updaterExitCode"] = updaterExit,
                ["legacyProcessId"] = outcome.LegacyProcessId,
                ["legacyPort"] = legacyPort,
                ["configuredPort"] = configuredPort,
                ["restoredPort"] = restoredPort,
                ["beforeRequestId"] = before.RequestId,
                ["afterRequestId"] = after.RequestId,
                ["datasetRecordCount"] = DatasetEvidenceReader.CountRecords(datasetDirectory),
                ["datasetExportEnabled"] = settings.DatasetExportEnabled,
                ["datasetExportPath"] = settings.DatasetExportPath,
                ["transientMaxRetries"] = settings.TransientMaxRetries,
                ["closeToTray"] = settings.CloseToTray,
            });
        }
        catch (Exception ex)
        {
            fixture.WriteSummary("t032-rollback-request-settings-dataset", new Dictionary<string, object?>
            {
                ["state"] = "Failed",
                ["stage"] = stage,
                ["package"] = Path.GetFileName(package),
                ["error"] = ex.ToString(),
            });
            throw;
        }
        finally
        {
            listener?.Stop();
            TrackRootProcesses(fixture.Released);
            fixture.CopyStateEvidence("t032-rollback-request-settings-dataset");
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact(Explicit = true)]
    public async Task LegacyV1124_ManualFallback_Migrates()
    {
        if (IsElevated()) Assert.Skip("Manual fallback acceptance requires an unelevated process.");
        using var fixture = new LegacyReleasedFixture();
        using var key = new TestSigningKey();
        var port = FreePort();
        try
        {
            var artifact = await BuildBridgeAsync(fixture, key);
            CopyDirectory(artifact.LegacyBinaries, fixture.InstallRoot);
            var start = fixture.CreateProcess("pwsh", captureOutput: true);
            start.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
            AddArguments(start, "-NoProfile", "-File", Path.Combine(RepositoryRoot, "scripts", "Invoke-LegacyBridgeMigration.ps1"),
                "-PackagePath", artifact.OuterZip, "-SignaturePath", artifact.OuterZip + ".sig",
                "-PublicKeyBase64", key.PublicKeyBase64, "-InstallRoot", fixture.InstallRoot,
                "-StateDirectory", fixture.StateDirectory, "-Port", port.ToString());
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start manual fallback.");
            fixture.Track(process);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
            Assert.True(process.ExitCode == 0, await process.StandardError.ReadToEndAsync());

            var committed = await WaitOutcomeAsync(fixture.StateDirectory, "Committed");
            Assert.Equal("1.13.5", committed.ReleaseId);
            // Cùng hợp đồng post-commit với BridgePackage: Owner stable bind port từ DB settings.
            var stablePort = ComponentRequestProbe.ReadConfiguredPort(fixture.PersistentDataDirectory);
            await WaitForHealthAsync(stablePort, fixture);
            await StopProcessAsync(committed.AppProcessId!.Value);
        }
        finally { TrackRootProcesses(fixture); }
    }

    [Fact(Explicit = true)]
    public async Task OwnerStartupFailure_RetiresInitialKeeperAndOwner()
    {
        if (IsElevated()) Assert.Skip("Owner startup acceptance requires an unelevated process.");
        using var fixture = new LegacyReleasedFixture();
        using var key = new TestSigningKey();
        try
        {
            var initial = await BuildInitialGenerationAsync(fixture, key);
            var ownerExe = Path.Combine(initial.GenerationDirectory, "Owner", "RouterBalancing.SocketOwner.exe");
            var ownerStart = fixture.CreateProcess(ownerExe);
            ownerStart.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
            AddArguments(ownerStart, "--generation-dir", initial.GenerationDirectory,
                "--package", initial.PackagePath, "--signature", initial.PackagePath + ".sig",
                "--public-key", key.PublicKeyBase64, "--port", "-1");
            using var owner = Process.Start(ownerStart)
                ?? throw new InvalidOperationException("Cannot start Owner with invalid port.");
            fixture.Track(owner);
            try
            {
                await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
            }
            catch (TimeoutException)
            {
                var tracePath = Path.Combine(fixture.StateDirectory, "owner-startup-trace.log");
                var trace = File.Exists(tracePath) ? await File.ReadAllTextAsync(tracePath) : "missing";
                var keeperTracePath = Path.Combine(fixture.StateDirectory, "keeper-startup-trace.log");
                var keeperTrace = File.Exists(keeperTracePath) ? await File.ReadAllTextAsync(keeperTracePath) : "missing";
                throw new TimeoutException($"Owner startup did not exit. Trace:\n{trace}\nKeeper:\n{keeperTrace}");
            }

            Assert.NotEqual(0, owner.ExitCode);
            Assert.Equal(0, CountProcessesUnder(Path.Combine(initial.GenerationDirectory, "Owner")));
            Assert.Equal(0, CountProcessesUnder(Path.Combine(initial.GenerationDirectory, "Keeper")));
        }
        finally { TrackRootProcesses(fixture); }
    }

    [Fact(Explicit = true)]
    public async Task LegacyV1124_SecondBootstrapperDuringRestore_FailsFastWithoutImageConflict()
    {
        if (IsElevated()) Assert.Skip("Second bootstrapper acceptance requires an unelevated process.");
        using var fixture = new LegacyReleasedFixture();
        using var key = new TestSigningKey();
        // Owner bind Kestrel trên IPAddress.Any (IPv4); listener IPv6Any không chặn bind IPv4
        // trên Windows nên injection phải giữ đúng 127.0.0.1 (cơ chế giống T032 port hold).
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var artifact = await BuildBridgeAsync(fixture, key);
            var update = RunLegacyUpdaterAsync(fixture, key, artifact.LegacyBinaries, artifact.OuterZip, port);
            await WaitForFileAsync(Path.Combine(fixture.StateDirectory, "legacy-restore-pending"));
            var second = fixture.CreateProcess(Path.Combine(fixture.InstallRoot, "router-balancing.exe"));
            second.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
            second.Environment["ROUTER_BALANCING_LEGACY_MIGRATION_PORT"] = port.ToString();
            using var secondary = Process.Start(second)
                ?? throw new InvalidOperationException("Cannot start secondary bootstrapper.");
            fixture.Track(secondary);
            await secondary.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.NotEqual(0, secondary.ExitCode);
            Assert.Equal(0, await update);
            var outcome = await WaitOutcomeAsync(fixture.StateDirectory, "RolledBack");
            AssertLegacyHashes(fixture, artifact.LegacyBinaries);
            if (outcome.LegacyProcessId > 0) await StopProcessAsync(outcome.LegacyProcessId.Value);
        }
        finally
        {
            listener.Stop();
            TrackRootProcesses(fixture);
        }
    }

    internal static async Task WaitForFileAsync(string path)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(120);
        while (!File.Exists(path))
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Restore pending marker was not created.");
            await Task.Delay(10);
        }
    }

    internal static Task<int> RunLegacyUpdaterAsync(LegacyReleasedFixture fixture, TestSigningKey key,
        string legacy, string zip, int port) =>
        RunLegacyUpdaterAsync(fixture, key.PublicKeyBase64, legacy, zip, port);

    internal static async Task<int> RunLegacyUpdaterAsync(LegacyReleasedFixture fixture, string publicKeyBase64,
        string legacy, string zip, int port, bool copyLegacyToInstall = true, int? parentPid = null,
        string? previousBaseUri = null)
    {
        if (copyLegacyToInstall) CopyDirectory(legacy, fixture.InstallRoot);
        var shadow = Path.Combine(fixture.Root, "updater-shadow");
        CopyDirectory(legacy, shadow);
        var isolatedZip = Path.Combine(fixture.Root, "update-package.zip");
        File.Copy(zip, isolatedZip, overwrite: true);
        if (File.Exists(zip + ".sig")) File.Copy(zip + ".sig", isolatedZip + ".sig", overwrite: true);
        var start = fixture.CreateProcess(Path.Combine(shadow, "RouterBalancing.Updater.exe"), captureOutput: true);
        start.WorkingDirectory = shadow;
        start.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = publicKeyBase64;
        start.Environment["ROUTER_BALANCING_LEGACY_MIGRATION_PORT"] = port.ToString();
        if (previousBaseUri is not null) start.Environment["ROUTER_BALANCING_PREVIOUS_BASE_URI"] = previousBaseUri;
        AddArguments(start, "--zip", isolatedZip, "--pid", parentPid?.ToString() ?? "99999999",
            "--app-dir", fixture.InstallRoot);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start legacy updater.");
        fixture.Track(process);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            // Frozen updater có retry path dài khi launch fail trên VM; 8 phút để phân định
            // "chậm nhưng xong" vs "kẹt thật" (scene diagnostics đi theo exception).
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(8));
        }
        catch (TimeoutException)
        {
            // Updater frozen có thể kẹt với package lỗi trên VM chậm; hiện trường phải đi theo
            // exception vì fixture Dispose xóa file diagnostics trước khi evidence được thu.
            var children = string.Join("; ", Process.GetProcesses()
                .Where(candidate =>
                {
                    try { return candidate.MainModule?.FileName?.StartsWith(fixture.Root, StringComparison.OrdinalIgnoreCase) == true; }
                    catch { return false; }
                })
                .Select(candidate => $"{candidate.Id}:{candidate.ProcessName}"));
            var partial = stdout.IsCompleted ? await stdout : "<stdout pending>";
            var partialError = stderr.IsCompleted ? await stderr : "<stderr pending>";
            var scene = $"Legacy updater did not exit within 8m. Children under root: [{children}] " +
                $"Partial STDOUT: {partial} Partial STDERR: {partialError}";
            try
            {
                File.WriteAllText(Path.Combine(fixture.StateDirectory, "legacy-updater-timeout.log"), scene);
            }
            catch (Exception diagnosticEx) when (diagnosticEx is IOException or UnauthorizedAccessException)
            {
                // Diagnostic file là best-effort; exception message giữ evidence chính.
            }
            throw new TimeoutException(scene);
        }
        var output = await stdout;
        var error = await stderr;
        File.WriteAllText(Path.Combine(fixture.StateDirectory, "legacy-updater-direct.log"),
            $"ExitCode={process.ExitCode}\nSTDOUT\n{output}\nSTDERR\n{error}");
        return process.ExitCode;
    }

    internal static string RepackOuter(BridgeArtifact artifact, TestSigningKey key, string name,
        Action<string>? nestedMutation, Action<string>? outerMutation)
    {
        if (nestedMutation is not null)
        {
            nestedMutation(artifact.NestedDirectory);
            File.Delete(Path.Combine(artifact.NestedDirectory, "bundle.json"));
            WriteManifest(artifact.NestedDirectory, "1.13.5-legacy");
            var package = Path.Combine(artifact.OuterDirectory, "LegacyMigration", "package.zip");
            File.Delete(package);
            ZipFile.CreateFromDirectory(artifact.NestedDirectory, package);
            File.WriteAllText(package + ".sig", key.SignToBase64(File.ReadAllBytes(package)));
        }
        outerMutation?.Invoke(artifact.OuterDirectory);
        File.Delete(Path.Combine(artifact.OuterDirectory, "bundle.json"));
        WriteManifest(artifact.OuterDirectory, "1.13.5");
        var zip = Path.Combine(Path.GetDirectoryName(artifact.OuterZip)!, name + ".zip");
        ZipFile.CreateFromDirectory(artifact.OuterDirectory, zip);
        File.WriteAllText(zip + ".sig", key.SignToBase64(File.ReadAllBytes(zip)));
        return zip;
    }

    internal static async Task<int> RunManualRecoveryAsync(LegacyReleasedFixture fixture)
    {
        var start = fixture.CreateProcess("pwsh");
        AddArguments(start, "-NoProfile", "-File", Path.Combine(RepositoryRoot, "scripts", "LegacyRecovery.ps1"),
            "-InstallRoot", fixture.InstallRoot, "-StateDirectory", fixture.StateDirectory, "-NoLaunch");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start manual recovery.");
        fixture.Track(process);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return process.ExitCode;
    }

    internal static void AssertLegacyHashes(LegacyReleasedFixture fixture, string legacy)
    {
        foreach (var name in new[] { "router-balancing.exe", "router-balancing.deps.json",
            "router-balancing.runtimeconfig.json", "hostfxr.dll" })
        {
            var expected = System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(Path.Combine(legacy, name)));
            var actual = System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(Path.Combine(fixture.InstallRoot, name)));
            Assert.Equal(expected, actual);
        }
    }

    internal static async Task<BridgeArtifact> BuildBridgeAsync(LegacyReleasedFixture fixture, TestSigningKey key)
    {
        var legacy = await EnsureReleasedV1124Async();
        var build = Path.Combine(fixture.Root, "build");
        var app = Path.Combine(build, "app");
        var keeper = Path.Combine(build, "keeper");
        var owner = Path.Combine(build, "owner");
        var bootstrapper = Path.Combine(build, "bootstrapper");
        await PublishAsync("src/RouterBalancing.Keeper/RouterBalancing.Keeper.csproj", keeper, "Debug");
        await PublishAsync("src/RouterBalancing.SocketOwner/RouterBalancing.SocketOwner.csproj", owner, "Debug");
        await PublishAsync("router-balancing/router-balancing.csproj", app, "Debug",
            "-f", "net10.0-windows10.0.19041.0", "-p:UseMonoRuntime=false");
        await PublishAsync("src/RouterBalancing.LegacyMigrationBootstrap/RouterBalancing.LegacyMigrationBootstrap.csproj",
            bootstrapper, "Debug", "-p:SelfContained=true");
        var script = Path.Combine(RepositoryRoot, "scripts", "publish-legacy-bridge.ps1");
        var output = Path.Combine(build, "output");
        var start = new ProcessStartInfo
        {
            FileName = "pwsh",
            WorkingDirectory = RepositoryRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["UPDATE_SIGNING_KEY"] = Convert.ToBase64String(key.ExportPkcs8PrivateKey());
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(script);
        AddArguments(start, "-ReleaseId", "1.13.5", "-PackageId", "v1.13.5", "-OutputRoot", output,
            "-AppSource", app, "-KeeperSource", keeper, "-OwnerSource", owner,
            "-BootstrapperSource", bootstrapper, "-LegacyBackupSource", legacy);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start bridge publisher.");
        var scriptStdout = process.StandardOutput.ReadToEndAsync();
        var scriptStderr = process.StandardError.ReadToEndAsync();
        try
        {
            // Hash + zip ~1.1GB payload: máy VM bận có thể vượt 2 phút; budget rộng + giữ output một phần.
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(6));
        }
        catch (TimeoutException)
        {
            var partial = scriptStdout.IsCompleted ? await scriptStdout : "<stdout pending>";
            throw new TimeoutException($"Bridge publisher did not exit within 6m. Partial STDOUT: {partial}");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Bridge publish failed: {await scriptStderr}");
        var outer = Path.Combine(output, "outer", "Generations", "1.13.5");
        var zip = Path.Combine(build, "router-balancing-v1.13.5-win.zip");
        ZipFile.CreateFromDirectory(outer, zip);
        var signature = zip + ".sig";
        File.WriteAllText(signature, key.SignToBase64(File.ReadAllBytes(zip)));
        Assert.True(PackageSignatureVerifier.Verify(zip, signature, key.PublicKeyBase64));
        return new BridgeArtifact(zip, legacy, outer, Path.Combine(output, "nested", "Generations", "1.13.5-legacy"),
            Path.Combine(app, "router-balancing.exe"));
    }

    internal static async Task<string> EnsureReleasedV1124Async()
    {
        var cache = Path.Combine(Path.GetTempPath(), "rb-released-assets");
        Directory.CreateDirectory(cache);
        var zip = Path.Combine(cache, "router-balancing-v1.12.4-win.zip");
        var signature = zip + ".sig";
        if (!File.Exists(zip) || !File.Exists(signature))
        {
            var start = new ProcessStartInfo
            {
                FileName = "gh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("release");
            start.ArgumentList.Add("download");
            start.ArgumentList.Add("v1.12.4");
            start.ArgumentList.Add("--repo");
            start.ArgumentList.Add("HKStudio011/router-balancing");
            start.ArgumentList.Add("--pattern");
            start.ArgumentList.Add("router-balancing-v1.12.4-win.zip*");
            start.ArgumentList.Add("--dir");
            start.ArgumentList.Add(cache);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start gh.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Released fixture download failed: {await process.StandardError.ReadToEndAsync()}");
        }
        if (!PackageSignatureVerifier.Verify(zip, signature, PackageSignatureVerifier.ReleasePublicKeyBase64))
            throw new InvalidDataException("Released v1.12.4 fixture signature is invalid.");
        var extracted = Path.Combine(cache, "v1.12.4");
        if (!File.Exists(Path.Combine(extracted, "router-balancing.exe")))
        {
            if (Directory.Exists(extracted)) Directory.Delete(extracted, recursive: true);
            ZipFile.ExtractToDirectory(zip, extracted);
        }
        return extracted;
    }

    internal static async Task<Outcome> WaitOutcomeAsync(string stateDirectory, string? expectedState = null,
        TimeSpan? timeout = null)
    {
        var path = Path.Combine(stateDirectory, "legacy-bootstrap-result.json");
        var budget = timeout ?? TimeSpan.FromMinutes(3);
        var deadline = DateTime.UtcNow + budget;
        string? observedState = null;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
                var root = document.RootElement;
                var state = root.GetProperty("state").GetString();
                if (state is "Committed" or "RolledBack" or "RecoveryRequired")
                {
                    observedState = state;
                    if (expectedState is null || state == expectedState)
                    {
                        return new Outcome(state, root.TryGetProperty("releaseId", out var release)
                            ? release.GetString() : null,
                            root.TryGetProperty("generationDirectory", out var generation)
                                ? generation.GetString() : null,
                            root.TryGetProperty("appProcessId", out var appPid) && appPid.ValueKind == JsonValueKind.Number
                                ? appPid.GetInt32() : null,
                            root.TryGetProperty("legacyProcessId", out var legacyPid) && legacyPid.ValueKind == JsonValueKind.Number
                                ? legacyPid.GetInt32() : null,
                            root.TryGetProperty("error", out var error) ? error.GetString() : null);
                    }
                }
            }
            await Task.Delay(200);
        }
        var diagnostics = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(stateDirectory, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
                    || (Path.GetFileName(file).StartsWith("legacy-", StringComparison.OrdinalIgnoreCase)
                        && file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
                {
                    try
                    {
                        diagnostics.Add($"FILE {file}\n{await File.ReadAllTextAsync(file)}");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // WebView2/AV giữ lock file diagnostic; ghi chú thay vì để IOException che timeout thật.
                        diagnostics.Add($"FILE {file}\n<unreadable: {ex.GetType().Name}: {ex.Message}>");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add($"<diagnostics enumeration stopped: {ex.GetType().Name}: {ex.Message}>");
        }
        // Outcome lệch state kỳ vọng phải hiện rõ trong message, không để người chạy phải moi JSON thủ công.
        var mismatch = observedState is null
            ? string.Empty
            : $" Last observed state: {observedState} (expected: {expectedState ?? observedState}).";
        throw new TimeoutException($"Migration outcome was not persisted within {budget}.{mismatch}\n"
            + string.Join("\n", diagnostics));
    }

    internal static async Task PublishAsync(string project, string output, string configuration,
        params string[] extraArguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = RepositoryRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("publish");
        start.ArgumentList.Add(Path.Combine(RepositoryRoot, project));
        foreach (var argument in extraArguments) start.ArgumentList.Add(argument);
        AddArguments(start, "-c", configuration, "-r", "win-x64", "--self-contained", "true", "-o", output);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start dotnet publish.");
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5));
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Publish failed {project}: {await process.StandardError.ReadToEndAsync()}");
    }

    internal static async Task WaitForHealthAsync(int port, LegacyReleasedFixture? fixture = null)
    {
        using var client = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}") };
        // App tự chờ role record tới 2 phút (WaitForRoleAsync) — probe phải không ngặt hơn product.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(120);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if ((await client.GetAsync("/health")).StatusCode == HttpStatusCode.OK) return;
            }
            catch (HttpRequestException) { }
            await Task.Delay(100);
        }
        throw new TimeoutException($"Migrated Owner did not become healthy on port {port}." +
            (fixture is null ? string.Empty : DescribeFixtureForDiagnostics(fixture.Root, fixture.StateDirectory)));
    }

    private static async Task WaitForBootstrapperExitAsync(string installRoot, TimeSpan timeout)
    {
        var bootstrapper = Path.Combine(installRoot, "router-balancing.exe");
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var alive = Process.GetProcesses().Any(candidate =>
            {
                try
                {
                    return string.Equals(candidate.MainModule?.FileName, bootstrapper,
                        StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
                    or System.ComponentModel.Win32Exception)
                {
                    return false;
                }
            });
            if (!alive) return;
            await Task.Delay(250);
        }
        throw new TimeoutException("Migration bootstrapper did not exit before stable launch.");
    }

    private static string ReadTailIfExists(string path, int max = 2000)
    {
        try
        {
            if (!File.Exists(path)) return "<missing>";
            var text = File.ReadAllText(path);
            return text.Length > max ? text[^max..] : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"<unreadable: {ex.Message}>";
        }
    }

    private static string DescribeFixtureForDiagnostics(string root, string stateDirectory)
    {
        try
        {
            var logs = Directory.Exists(stateDirectory)
                ? string.Join("; ", Directory.EnumerateFiles(stateDirectory, "*.log", SearchOption.AllDirectories)
                    .Take(12).Select(path =>
                    {
                        var text = File.ReadAllText(path);
                        if (text.Length > 600) text = text[^600..];
                        return $"{Path.GetRelativePath(stateDirectory, path)}={text}";
                    }))
                : "<state missing>";
            var processes = string.Join("; ", Process.GetProcesses()
                .Where(candidate =>
                {
                    try { return candidate.MainModule?.FileName?.StartsWith(root, StringComparison.OrdinalIgnoreCase) == true; }
                    catch { return false; }
                })
                .Select(candidate => $"{candidate.Id}:{candidate.ProcessName}"));
            return $"\nDiagnostics: processes=[{processes}] logs=[{logs}]";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"\nDiagnostics unavailable: {ex.Message}";
        }
    }

    /// <summary>
    /// Start released v1.12.4 và chờ owned health; exit sớm (single-instance: orphan
    /// WebView2/crashpad từ kill trước có thể giữ handle vài chục giây) được retry có giới hạn
    /// vì holder là transient trong fixture-isolated context. Timeout (app sống nhưng không
    /// healthy) không retry — đó là failure thật, cần diagnostics.
    /// </summary>
    private static async Task<Process> StartLegacyReadyAsync(ComponentUpdateFixture fixture,
        ProcessStartInfo startInfo, string description)
    {
        for (var attempt = 1; ; attempt++)
        {
            var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Cannot start released v1.12.4 ({description}).");
            fixture.Track(process);
            try
            {
                await LegacyProcessReadiness.WaitAsync(process, TimeSpan.FromSeconds(30),
                    TestContext.Current.CancellationToken);
                return process;
            }
            catch (InvalidOperationException) when (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(20 * attempt), TestContext.Current.CancellationToken);
            }
            catch (InvalidOperationException exitFailure)
            {
                throw new InvalidOperationException(
                    $"Legacy App exited before becoming healthy after {attempt} attempts ({description}). " +
                    DescribeFixtureForDiagnostics(fixture.Root, fixture.StateDirectory), exitFailure);
            }
        }
    }

    internal static async Task StopProcessAsync(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
        catch (ArgumentException) { }
    }

    internal static void TrackRootProcesses(LegacyReleasedFixture fixture)
    {
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (path is not null && path.StartsWith(fixture.Root, StringComparison.OrdinalIgnoreCase))
                    fixture.Track(process);
                else
                    process.Dispose();
            }
            catch
            {
                process.Dispose();
            }
        }
    }

    internal static int CountProcessesUnder(string root)
    {
        return Process.GetProcesses().Count(process =>
        {
            try { return process.MainModule?.FileName?.StartsWith(root, StringComparison.OrdinalIgnoreCase) == true; }
            catch { return false; }
        });
    }

    internal static void CopyDirectory(string source, string destination)
    {
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(directory.Replace(source, destination, StringComparison.OrdinalIgnoreCase));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = file.Replace(source, destination, StringComparison.OrdinalIgnoreCase);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    internal static void AddArguments(ProcessStartInfo start, params string[] arguments)
    {
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
    }

    internal static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    internal static string RepositoryRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "router-balancing.slnx")))
                directory = directory.Parent;
            return directory?.FullName ?? throw new InvalidOperationException("Cannot locate repository root.");
        }
    }

    internal static bool IsElevated()
    {
        if (!OpenProcessToken(GetCurrentProcess(), 0x0008, out var token)) return true;
        try
        {
            var elevation = new TokenElevation();
            return !GetTokenInformation(token, 20, ref elevation,
                System.Runtime.InteropServices.Marshal.SizeOf<TokenElevation>(), out _) || elevation.TokenIsElevated != 0;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    internal struct TokenElevation
    {
        public int TokenIsElevated;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    internal static extern IntPtr GetCurrentProcess();

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static extern bool CloseHandle(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        ref TokenElevation tokenInformation, int tokenInformationLength, out int returnLength);

    private static ProbeSettings ReadProbeSettings(string dataDirectory)
    {
        var options = new DbContextOptionsBuilder<RouterBalancingDbContext>()
            .UseSqlite($"Data Source={Path.Combine(dataDirectory, "router-balancing.db")};Pooling=False")
            .Options;
        using var settings = new AppSettingsService(new ProbeSettingsDbContextFactory(options));
        return new ProbeSettings(settings.DatasetExportEnabled, settings.DatasetExportPath,
            settings.TransientMaxRetries, settings.CloseToTray);
    }

    private sealed class ProbeSettingsDbContextFactory(DbContextOptions<RouterBalancingDbContext> options)
        : IDbContextFactory<RouterBalancingDbContext>
    {
        public RouterBalancingDbContext CreateDbContext() => new(options);
    }

    private sealed record ProbeSettings(bool DatasetExportEnabled, string DatasetExportPath,
        int TransientMaxRetries, bool CloseToTray);

    internal sealed record BridgeArtifact(string OuterZip, string LegacyBinaries, string OuterDirectory,
        string NestedDirectory, string ValidAppExecutable);
    internal sealed record Outcome(string? State, string? ReleaseId, string? GenerationDirectory,
        int? AppProcessId, int? LegacyProcessId, string? Error);
}
