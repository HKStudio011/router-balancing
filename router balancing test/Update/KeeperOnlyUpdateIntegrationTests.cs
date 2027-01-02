using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.Core.Dataset;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Storage;
using RouterBalancing.Core.Logging;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.Handoff;
using router_balancing_test.Keeper;

namespace router_balancing_test.Update;

public sealed class KeeperOnlyUpdateIntegrationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-keeper-integration-").FullName;

    [Theory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrepareKeeperAsync_RealHandoff_DrainsDatasetAndCommits(bool combined)
    {
        using var key = new TestSigningKey();
        await using var fixture = new Processes.HandoffProcessFixture(
            new GatedUpstream(validChatResponse: true), new GatedUpstream(validChatResponse: true));
        using var processes = new GenerationProcessRegistry();
        var candidate = await CreateRealCandidateAsync(key);
        var datasetDirectory = NewTempDirectory("dataset");
        var previous = CaptureEnvironment();
        try
        {
            ConfigureEnvironment(fixture, key);
            InitializeCandidateDatabase();
            fixture.Settings.Set(SettingsKeys.DatasetExportEnabled, true);
            fixture.Settings.Set(SettingsKeys.DatasetExportPath, datasetDirectory);
            await fixture.StartOldOnlyAsync();
            fixture.OldUpstream.Release();
            var clientKey = await fixture.CreateClientKeyAsync();
            var requestId = await SendAsync(fixture, clientKey);
            await DatasetEvidenceReader.WaitForSingleRecordAsync(datasetDirectory, requestId,
                TimeSpan.FromSeconds(10));
            var launchRecord = Path.Combine(Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY")!,
                "owner-launch.json");
            var updates = new GenerationUpdateService(fixture.Registry, fixture.Coordinator, processes,
                currentPayloadRoot: candidate.Current);
            if (combined)
            {
                var app = candidate.Manifest.Components.Single(component => component.Kind == ComponentKind.App);
                candidate.Manifest.Components[0] = app with { Changed = true, Version = "1.14.0" };
                File.WriteAllText(Path.Combine(candidate.Request.FinalDirectory, "component-manifest.json"),
                    System.Text.Json.JsonSerializer.Serialize(candidate.Manifest));
                WriteBundle(candidate.Request.FinalDirectory, "1.14.0");
                File.Delete(candidate.Request.PackagePath);
                ZipFile.CreateFromDirectory(candidate.Request.FinalDirectory, candidate.Request.PackagePath);
                File.WriteAllText(candidate.Request.SignaturePath,
                    key.SignToBase64(File.ReadAllBytes(candidate.Request.PackagePath)));
                Directory.CreateDirectory(Path.GetDirectoryName(launchRecord)!);
                File.WriteAllText(launchRecord, "previous-launch-record");
                await updates.PrepareCombinedKeeperAsync(candidate.Manifest, candidate.Request, CancellationToken.None);
            }
            else
            {
                await updates.PrepareKeeperOnlyAsync(candidate.Manifest, candidate.Request, CancellationToken.None);
            }
            await updates.WaitForCommittedHandoffAsync().WaitAsync(TimeSpan.FromSeconds(60));

            var handoff = fixture.Coordinator.Current!;
            Assert.Equal(HandoffLifecycleState.Committed, handoff.State);
            Assert.NotEqual(fixture.OldGenerationId, fixture.Registry.Current.Id);
            Assert.False(fixture.Registry.Contains(fixture.OldGenerationId));
            Assert.Equal(1, DatasetEvidenceReader.CountRecords(datasetDirectory));
            var dailyFile = Path.Combine(datasetDirectory,
                DatasetPaths.FileName(DateOnly.FromDateTime(DateTime.UtcNow)));
            Assert.True(File.GetLastWriteTimeUtc(dailyFile) <= handoff.ActivationCommittedAt);
            Assert.True(IsProcessRunning(candidate.KeeperExecutable));
            if (combined)
            {
                Assert.Equal("previous-launch-record", File.ReadAllText(launchRecord));
                await Assert.ThrowsAsync<InvalidDataException>(() => updates.FinalizeCombinedLaunchAsync(candidate.Request));
                Assert.Equal("previous-launch-record", File.ReadAllText(launchRecord));
                Directory.Delete(candidate.Current, recursive: true);
                CopyDirectory(candidate.Request.FinalDirectory, candidate.Current);
                await updates.FinalizeCombinedLaunchAsync(candidate.Request);
                using var record = System.Text.Json.JsonDocument.Parse(File.ReadAllText(launchRecord));
                Assert.Equal(candidate.Current, record.RootElement.GetProperty("generationDirectory").GetString());
                Assert.Equal(Path.Combine(candidate.Current, "Owner", "RouterBalancing.SocketOwner.exe"),
                    record.RootElement.GetProperty("ownerExecutablePath").GetString());
                Assert.True(record.RootElement.GetProperty("currentPayload").GetBoolean());
            }
        }
        finally
        {
            await processes.RetireAllAsync();
            RestoreEnvironment(previous);
        }
    }

    [Fact(Explicit = true)]
    public async Task PrepareKeeperOnlyAsync_PreCommitFailure_RollsBackAndRetiresCandidate()
    {
        using var key = new TestSigningKey();
        await using var fixture = new Processes.HandoffProcessFixture(
            new GatedUpstream(validChatResponse: true), new GatedUpstream(validChatResponse: true));
        using var processes = new GenerationProcessRegistry();
        var candidate = await CreateRealCandidateAsync(key);
        var datasetDirectory = NewTempDirectory("dataset");
        var previous = CaptureEnvironment();
        try
        {
            ConfigureEnvironment(fixture, key);
            InitializeCandidateDatabase();
            fixture.Settings.Set(SettingsKeys.DatasetExportEnabled, true);
            fixture.Settings.Set(SettingsKeys.DatasetExportPath, datasetDirectory);
            await fixture.StartOldOnlyAsync();
            fixture.OldUpstream.Release();
            var clientKey = await fixture.CreateClientKeyAsync();
            await SendAsync(fixture, clientKey);
            var invalidPath = Path.Combine(datasetDirectory, "not-a-directory");
            File.WriteAllText(invalidPath, "x");
            fixture.Settings.Set(SettingsKeys.DatasetExportPath, invalidPath);
            await SendAsync(fixture, clientKey);
            await WaitUntilAsync(() => fixture.Log.Query(new LogQuery()).Any(entry =>
                entry.Message.Contains("open daily file", StringComparison.Ordinal)));
            var updates = new GenerationUpdateService(fixture.Registry, fixture.Coordinator, processes,
                currentPayloadRoot: candidate.Current);

            await updates.PrepareKeeperOnlyAsync(candidate.Manifest, candidate.Request, CancellationToken.None);
            await updates.Completion.WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(HandoffLifecycleState.Aborted, fixture.Coordinator.Current!.State);
            Assert.Equal(fixture.OldGenerationId, fixture.Registry.Current.Id);
            Assert.Equal(fixture.OldGenerationId, fixture.Registry.Ingress.Id);
            Assert.False(fixture.Registry.Contains(fixture.Coordinator.Current.NewGenerationId));
            Assert.False(IsProcessRunning(candidate.KeeperExecutable));
        }
        finally
        {
            await processes.RetireAllAsync();
            RestoreEnvironment(previous);
        }
    }

    [Fact(Explicit = true)]
    public async Task KeeperHandoff_Cancel_RollsBackAndCompletesOriginalRequest()
    {
        using var key = new TestSigningKey();
        await using var fixture = new Processes.HandoffProcessFixture(
            new GatedUpstream(), new GatedUpstream());
        using var processes = new GenerationProcessRegistry();
        var candidate = await CreateRealCandidateAsync(key);
        var previous = CaptureEnvironment();
        try
        {
            ConfigureEnvironment(fixture, key);
            InitializeCandidateDatabase();
            await fixture.StartOldOnlyAsync();
            var clientKey = await fixture.CreateClientKeyAsync();
            var originalResponse = SendAsync(fixture, clientKey);
            await fixture.OldUpstream.Entered.WaitAsync(TimeSpan.FromSeconds(10));
            // Post-drain countdown (task 1): visible work (request in-flight) không bao giờ
            // kích hoạt timeout — nhánh "timeout" của theory cũ đã lỗi thời; đồng hồ chỉ bound
            // residue sau drain. Controlled cancel vẫn là tín hiệu hủy của client/updater.
            var updates = new GenerationUpdateService(fixture.Registry, fixture.Coordinator, processes,
                currentPayloadRoot: candidate.Current);
            await updates.PrepareKeeperOnlyAsync(candidate.Manifest, candidate.Request, CancellationToken.None);

            await updates.CancelHandoffAsync();
            await updates.Completion.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(HandoffLifecycleState.Aborted, fixture.Coordinator.Current!.State);
            Assert.Equal(fixture.OldGenerationId, fixture.Registry.Current.Id);
            Assert.Equal(fixture.OldGenerationId, fixture.Registry.Ingress.Id);
            Assert.False(IsProcessRunning(candidate.KeeperExecutable));
            var oldStatus = await fixture.Registry.Current.Control.GetStatusAsync(
                new RouterBalancing.Contracts.Keeper.V1.StatusRequest
                {
                    GenerationId = fixture.OldGenerationId.ToString(),
                });
            fixture.OldUpstream.Release();
            try
            {
                Assert.False(string.IsNullOrWhiteSpace(await originalResponse.WaitAsync(TimeSpan.FromSeconds(10))));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Original response did not complete after rollback: {oldStatus}", ex);
            }
        }
        finally
        {
            fixture.OldUpstream.Release();
            await processes.RetireAllAsync();
            RestoreEnvironment(previous);
        }
    }

    private async Task<RealCandidate> CreateRealCandidateAsync(TestSigningKey key)
    {
        var current = CreateLayout("old-keeper");
        var candidate = CreateLayout("new-keeper", finalReleaseId: "1.14.0");
        Directory.Delete(Path.Combine(candidate, "Keeper"), recursive: true);
        await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
            "src/RouterBalancing.Keeper/RouterBalancing.Keeper.csproj",
            Path.Combine(candidate, "Keeper"), "Debug");
        WriteBundle(candidate, "1.14.0");
        var manifest = CreateManifest(candidate);
        File.WriteAllText(Path.Combine(candidate, "component-manifest.json"), System.Text.Json.JsonSerializer.Serialize(manifest));
        WriteBundle(candidate, "1.14.0");
        var package = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        ZipFile.CreateFromDirectory(candidate, package);
        File.WriteAllText(package + ".sig", key.SignToBase64(File.ReadAllBytes(package)));
        return new RealCandidate(current, manifest, new PrepareHandoffRequest
        {
            ReleaseId = "1.14.0",
            FinalDirectory = candidate,
            PackagePath = package,
            SignaturePath = package + ".sig",
            PublicKeyBase64 = key.PublicKeyBase64,
        }, Path.Combine(candidate, "Keeper", "RouterBalancing.Keeper.exe"));
    }

    private string CreateLayout(string keeperText, string? finalReleaseId = null)
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, "Generations",
            finalReleaseId ?? Guid.NewGuid().ToString("N"))).FullName;
        Directory.CreateDirectory(Path.Combine(root, "App"));
        Directory.CreateDirectory(Path.Combine(root, "Owner"));
        Directory.CreateDirectory(Path.Combine(root, "Keeper"));
        File.WriteAllText(Path.Combine(root, "router-balancing.exe"), "root");
        File.WriteAllText(Path.Combine(root, "App", "router-balancing.exe"), "app");
        File.WriteAllText(Path.Combine(root, "Owner", "RouterBalancing.SocketOwner.exe"), "owner");
        File.WriteAllText(Path.Combine(root, "Keeper", "RouterBalancing.Keeper.exe"), keeperText);
        foreach (var relative in new[]
        {
            "App/hostfxr.dll", "App/router-balancing.runtimeconfig.json",
            "Keeper/hostfxr.dll", "Keeper/RouterBalancing.Keeper.runtimeconfig.json",
            "router-balancing.runtimeconfig.json", "hostfxr.dll", "component-manifest.json",
        })
        {
            File.WriteAllText(Path.Combine(root, relative), "same");
        }
        WriteBundle(root, "1.14.0");
        return root;
    }

    private static ComponentUpdateManifest CreateManifest(string candidate)
    {
        using var bundle = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(candidate, "bundle.json")));
        var files = bundle.RootElement.GetProperty("files").EnumerateArray()
            .Select(file => new ComponentFile(file.GetProperty("path").GetString()!,
                file.GetProperty("sha256").GetString()!)).ToArray();
        var manifest = new ComponentUpdateManifest
        {
            ReleaseId = "1.14.0",
            ProtocolMajor = 1,
            ProtocolMinorMinimum = 0,
            ProtocolMinorMaximum = 0,
        };
        manifest.Components.Add(new ComponentPayload(ComponentKind.App, false, "1.13.5",
            files.Where(file => file.Path.StartsWith("App/", StringComparison.Ordinal)).ToList()));
        manifest.Components.Add(new ComponentPayload(ComponentKind.Owner, false, "1.13.5",
            files.Where(file => file.Path.StartsWith("Owner/", StringComparison.Ordinal)).ToList()));
        manifest.Components.Add(new ComponentPayload(ComponentKind.Keeper, true, "1.14.0",
            files.Where(file => file.Path.StartsWith("Keeper/", StringComparison.Ordinal)).ToList()));
        return manifest;
    }

    private static void WriteBundle(string root, string releaseId)
    {
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !path.Equals(Path.Combine(root, "bundle.json"), StringComparison.OrdinalIgnoreCase))
            .Select(path => new
            {
                path = Path.GetRelativePath(root, path).Replace('\\', '/'),
                sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    File.ReadAllBytes(path))).ToLowerInvariant(),
            }).ToArray();
        File.WriteAllText(Path.Combine(root, "bundle.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            releaseId,
            runtimeIdentifier = "win-x64",
            protocolMajor = 1,
            protocolMinorMinimum = 0,
            protocolMinorMaximum = 0,
            appEntryPoint = "App/router-balancing.exe",
            keeperEntryPoint = "Keeper/RouterBalancing.Keeper.exe",
            files,
        }));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Dataset log condition was not met.");
            await Task.Delay(25);
        }
    }

    private static async Task<string> SendAsync(Processes.HandoffProcessFixture fixture, string clientKey)
    {
        using var content = new StringContent(
            "{\"model\":\"m1\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]}",
            Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = content };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", clientKey);
        using var response = await fixture.Client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.GetValues("X-Request-Id").Single();
    }

    private static bool IsProcessRunning(string executable)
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
            finally
            {
                process.Dispose();
            }
        });
    }

    private static Dictionary<string, string?> CaptureEnvironment() => new()
    {
        ["ROUTER_BALANCING_DATA_DIRECTORY"] = Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY"),
        ["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY"),
        ["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = Environment.GetEnvironmentVariable("ROUTER_BALANCING_RELEASE_PUBLIC_KEY"),
    };

    private void ConfigureEnvironment(Processes.HandoffProcessFixture fixture, TestSigningKey key)
    {
        var data = Directory.CreateDirectory(Path.Combine(_root, "data")).FullName;
        Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", data);
        Environment.SetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY", Path.Combine(data, "candidate-runtime"));
        Environment.SetEnvironmentVariable("ROUTER_BALANCING_RELEASE_PUBLIC_KEY", key.PublicKeyBase64);
    }

    private static void RestoreEnvironment(IReadOnlyDictionary<string, string?> previous)
    {
        foreach (var pair in previous) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private string NewTempDirectory(string name)
    {
        var path = Path.Combine(_root, name + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private void InitializeCandidateDatabase()
    {
        var options = new DbContextOptionsBuilder<RouterBalancingDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "data", "router-balancing.db")};Pooling=False")
            .Options;
        DbInitializer.Initialize(new OptionsFactory(options));
    }

    private sealed class OptionsFactory(DbContextOptions<RouterBalancingDbContext> options)
        : IDbContextFactory<RouterBalancingDbContext>
    {
        public RouterBalancingDbContext CreateDbContext() => new(options);
    }

    private sealed record RealCandidate(string Current, ComponentUpdateManifest Manifest,
        PrepareHandoffRequest Request, string KeeperExecutable);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
