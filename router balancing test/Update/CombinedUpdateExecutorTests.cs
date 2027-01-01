using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.Core.Update;
using RouterBalancing.Updater;

namespace router_balancing_test.Update;

public sealed class CombinedUpdateExecutorTests : IDisposable
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
    };
    private readonly string _root = Directory.CreateTempSubdirectory("rb-combined-executor-").FullName;

    [Fact]
    public async Task ExecuteCombined_AllComponents_CommitsBackendBeforeAppAndFinalManifestMatchesDisk()
    {
        var install = CreateLayout("old-app", "old-owner", "old-keeper", "1.13.5");
        var candidate = CreateLayout("new-app", "new-owner", "new-keeper", "1.14.0",
            appChanged: true, ownerChanged: true, keeperChanged: true);
        var events = new List<string>();
        var owner = CreateOwnerExecutor(install.Root, events);
        var app = CreateAppExecutor(install.Root, events);
        var progress = new UpdateProgressReporter();
        var combined = new CombinedUpdateExecutor(install.Root, owner, app,
            (_, _, _) => { events.Add("keeper-prepare"); return Task.CompletedTask; },
            () => { events.Add("keeper-commit"); return Task.CompletedTask; },
            _ => { events.Add("launch-finalize"); return Task.CompletedTask; }, progress);

        var outcome = await combined.ExecuteCombinedAsync(candidate.Manifest, candidate.Root,
            Request(candidate), Identity(install.Root, "Owner", "RouterBalancing.SocketOwner.exe"),
            Identity(install.Root, "App", "router-balancing.exe"), CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.Committed, outcome);
        Assert.Equal(["keeper-prepare", "keeper-commit", "owner-stop", "owner-start", "app-stop", "app-start", "launch-finalize"], events);
        Assert.Equal("new-app", File.ReadAllText(Path.Combine(install.Root, "App", "router-balancing.exe")));
        Assert.Equal("new-owner", File.ReadAllText(Path.Combine(install.Root, "Owner", "RouterBalancing.SocketOwner.exe")));
        Assert.Equal("new-keeper", File.ReadAllText(Path.Combine(install.Root, "Keeper", "RouterBalancing.Keeper.exe")));
        Assert.Equal("root", File.ReadAllText(Path.Combine(install.Root, "router-balancing.exe")));
        Assert.Equal(File.ReadAllText(Path.Combine(candidate.Root, "component-manifest.json")),
            File.ReadAllText(Path.Combine(install.Root, "component-manifest.json")));
        GenerationBundleManifestLoader.LoadAndValidate(install.Root, "1.14.0", "win-x64");
        Assert.Empty(Directory.GetDirectories(_root, ".rb-combined-update-*"));
        Assert.Contains("ComponentUpdate", progress.Events.Select(entry => entry.Phase));
        Assert.Contains("Readiness", progress.Events.Select(entry => entry.Phase));
    }

    [Fact]
    public async Task ExecuteCombined_CandidateRootDiffersFromInstall_KeepsInstallRootAndCommits()
    {
        var install = CreateLayout("old-app", "old-owner", "old-keeper", "1.13.5");
        var candidate = CreateLayout("new-app", "new-owner", "new-keeper", "1.14.0",
            appChanged: true, ownerChanged: true, keeperChanged: true);
        // Root bootstrap được rebuild mỗi release (SourceRevisionId + ký + Core embedded) nên
        // hash root candidate không bao giờ khớp install — combined update phải giữ root install
        // thay vì từ chối package.
        File.WriteAllText(Path.Combine(candidate.Root, "router-balancing.exe"), "candidate-root");
        WriteBundle(candidate.Root, "1.14.0");
        var events = new List<string>();
        var combined = new CombinedUpdateExecutor(install.Root,
            CreateOwnerExecutor(install.Root, events), CreateAppExecutor(install.Root, events),
            (_, _, _) => { events.Add("keeper-prepare"); return Task.CompletedTask; },
            () => { events.Add("keeper-commit"); return Task.CompletedTask; },
            _ => { events.Add("launch-finalize"); return Task.CompletedTask; });

        var outcome = await combined.ExecuteCombinedAsync(candidate.Manifest, candidate.Root,
            Request(candidate), Identity(install.Root, "Owner", "RouterBalancing.SocketOwner.exe"),
            Identity(install.Root, "App", "router-balancing.exe"), CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.Committed, outcome);
        // Bytes root install bất biến — root candidate không bao giờ được ghi vào install.
        Assert.Equal("root", File.ReadAllText(Path.Combine(install.Root, "router-balancing.exe")));
        Assert.Equal("new-app", File.ReadAllText(Path.Combine(install.Root, "App", "router-balancing.exe")));
        Assert.Equal("new-owner", File.ReadAllText(Path.Combine(install.Root, "Owner", "RouterBalancing.SocketOwner.exe")));
        Assert.Equal("new-keeper", File.ReadAllText(Path.Combine(install.Root, "Keeper", "RouterBalancing.Keeper.exe")));
        // Bundle install recompute mô tả disk install: entry root có hash == root CŨ trên disk (không
        // phải root candidate); các entry component khớp bundle candidate đã ký.
        var installBundle = GenerationBundleManifestLoader.LoadAndValidate(install.Root, "1.14.0", "win-x64");
        Assert.Equal(Hash(Path.Combine(install.Root, "router-balancing.exe")),
            installBundle.Files.Single(file => file.Path == "router-balancing.exe").Sha256);
        var candidateBundle = GenerationBundleManifestLoader.LoadAndValidate(candidate.Root, "1.14.0", "win-x64");
        foreach (var entry in candidateBundle.Files.Where(file => file.Path.Contains('/')))
            Assert.Equal(entry.Sha256,
                installBundle.Files.Single(file => file.Path == entry.Path).Sha256);
        Assert.Empty(Directory.GetDirectories(_root, ".rb-combined-update-*"));
    }

    [Fact]
    public async Task ExecuteCombined_OwnerFailsAfterKeeperCommit_ReturnsRecoveryRequiredAndSkipsApp()
    {
        var install = CreateLayout("old-app", "old-owner", "old-keeper", "1.13.5");
        var candidate = CreateLayout("new-app", "new-owner", "new-keeper", "1.14.0",
            appChanged: true, ownerChanged: true, keeperChanged: true);
        MakeCandidateRootDiffer(candidate);
        var events = new List<string>();
        var owner = CreateOwnerExecutor(install.Root, events, failFirstStart: true);
        var app = CreateAppExecutor(install.Root, events);
        var combined = new CombinedUpdateExecutor(install.Root, owner, app,
            (_, _, _) => { events.Add("keeper-prepare"); return Task.CompletedTask; },
            () => { events.Add("keeper-commit"); return Task.CompletedTask; },
            _ => { events.Add("launch-finalize"); return Task.CompletedTask; });

        var outcome = await combined.ExecuteCombinedAsync(candidate.Manifest, candidate.Root,
            Request(candidate), Identity(install.Root, "Owner", "RouterBalancing.SocketOwner.exe"),
            Identity(install.Root, "App", "router-balancing.exe"), CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
        Assert.DoesNotContain("app-stop", events);
        Assert.Equal("old-app", File.ReadAllText(Path.Combine(install.Root, "App", "router-balancing.exe")));
        Assert.Equal("old-owner", File.ReadAllText(Path.Combine(install.Root, "Owner", "RouterBalancing.SocketOwner.exe")));
        Assert.Equal("old-keeper", File.ReadAllText(Path.Combine(install.Root, "Keeper", "RouterBalancing.Keeper.exe")));
        // Root install bất biến ở mọi failure path — root candidate không bao giờ được ghi.
        Assert.Equal("root", File.ReadAllText(Path.Combine(install.Root, "router-balancing.exe")));
        GenerationBundleManifestLoader.LoadAndValidate(install.Root, "1.13.5", "win-x64");
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public async Task ExecuteCombined_ComponentSubset_OnlyChangesDeclaredPayload(
        bool appChanged, bool ownerChanged, bool keeperChanged)
    {
        var install = CreateLayout("old-app", "old-owner", "old-keeper", "1.13.5");
        var candidate = CreateLayout(appChanged ? "new-app" : "old-app",
            ownerChanged ? "new-owner" : "old-owner", keeperChanged ? "new-keeper" : "old-keeper", "1.14.0",
            appChanged, ownerChanged, keeperChanged);
        var events = new List<string>();
        var combined = new CombinedUpdateExecutor(install.Root,
            CreateOwnerExecutor(install.Root, events), CreateAppExecutor(install.Root, events),
            (_, _, _) => { events.Add("keeper-prepare"); return Task.CompletedTask; },
            () => { events.Add("keeper-commit"); return Task.CompletedTask; },
            _ => { events.Add("launch-finalize"); return Task.CompletedTask; });

        var outcome = await combined.ExecuteCombinedAsync(candidate.Manifest, candidate.Root,
            Request(candidate), Identity(install.Root, "Owner", "RouterBalancing.SocketOwner.exe"),
            Identity(install.Root, "App", "router-balancing.exe"), CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.Committed, outcome);
        Assert.Equal(appChanged ? "new-app" : "old-app",
            File.ReadAllText(Path.Combine(install.Root, "App", "router-balancing.exe")));
        Assert.Equal(ownerChanged ? "new-owner" : "old-owner",
            File.ReadAllText(Path.Combine(install.Root, "Owner", "RouterBalancing.SocketOwner.exe")));
        Assert.Equal(keeperChanged ? "new-keeper" : "old-keeper",
            File.ReadAllText(Path.Combine(install.Root, "Keeper", "RouterBalancing.Keeper.exe")));
        Assert.Equal(keeperChanged, events.Contains("keeper-prepare"));
        Assert.Equal(ownerChanged, events.Contains("owner-stop"));
        Assert.Equal(appChanged, events.Contains("app-stop"));
        Assert.Equal(File.ReadAllText(Path.Combine(candidate.Root, "component-manifest.json")),
            File.ReadAllText(Path.Combine(install.Root, "component-manifest.json")));
        GenerationBundleManifestLoader.LoadAndValidate(install.Root, "1.14.0", "win-x64");
    }

    [Fact]
    public async Task ExecuteCombined_AppFailsAfterOwnerCommit_KeepsMixedStateAndReturnsRecoveryRequired()
    {
        var install = CreateLayout("old-app", "old-owner", "old-keeper", "1.13.5");
        var candidate = CreateLayout("new-app", "new-owner", "old-keeper", "1.14.0",
            appChanged: true, ownerChanged: true);
        MakeCandidateRootDiffer(candidate);
        var events = new List<string>();
        var combined = new CombinedUpdateExecutor(install.Root,
            CreateOwnerExecutor(install.Root, events), CreateAppExecutor(install.Root, events, failFirstStart: true),
            (_, _, _) => throw new InvalidOperationException("Keeper must not run"),
            () => throw new InvalidOperationException("Keeper must not run"),
            _ => throw new InvalidOperationException("Launch finalizer must not run"));

        var outcome = await combined.ExecuteCombinedAsync(candidate.Manifest, candidate.Root,
            Request(candidate), Identity(install.Root, "Owner", "RouterBalancing.SocketOwner.exe"),
            Identity(install.Root, "App", "router-balancing.exe"), CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
        Assert.Equal("old-app", File.ReadAllText(Path.Combine(install.Root, "App", "router-balancing.exe")));
        Assert.Equal("new-owner", File.ReadAllText(Path.Combine(install.Root, "Owner", "RouterBalancing.SocketOwner.exe")));
        Assert.Equal("old-keeper", File.ReadAllText(Path.Combine(install.Root, "Keeper", "RouterBalancing.Keeper.exe")));
        // Root install bất biến kể cả khi mixed state phải giữ lại để recovery.
        Assert.Equal("root", File.ReadAllText(Path.Combine(install.Root, "router-balancing.exe")));
        GenerationBundleManifestLoader.LoadAndValidate(install.Root, "1.14.0", "win-x64");
    }

    [Fact]
    public async Task ExecuteCombined_UnchangedOwnerDiffers_IsRejectedBeforeKeeper()
    {
        var install = CreateLayout("old-app", "old-owner", "old-keeper", "1.13.5");
        var candidate = CreateLayout("new-app", "unexpected-owner", "new-keeper", "1.14.0",
            appChanged: true, keeperChanged: true);
        var events = new List<string>();
        var combined = new CombinedUpdateExecutor(install.Root,
            CreateOwnerExecutor(install.Root, events), CreateAppExecutor(install.Root, events),
            (_, _, _) => { events.Add("keeper-prepare"); return Task.CompletedTask; },
            () => { events.Add("keeper-commit"); return Task.CompletedTask; },
            _ => { events.Add("launch-finalize"); return Task.CompletedTask; });

        await Assert.ThrowsAsync<InvalidDataException>(() => combined.ExecuteCombinedAsync(candidate.Manifest,
            candidate.Root, Request(candidate), Identity(install.Root, "Owner", "RouterBalancing.SocketOwner.exe"),
            Identity(install.Root, "App", "router-balancing.exe"), CancellationToken.None));

        Assert.Empty(events);
        GenerationBundleManifestLoader.LoadAndValidate(install.Root, "1.13.5", "win-x64");
    }

    [Fact]
    public async Task ExecuteCombined_WaitFailsAfterKeeperLaunch_ReturnsRecoveryRequired()
    {
        var install = CreateLayout("old-app", "old-owner", "old-keeper", "1.13.5");
        var candidate = CreateLayout("new-app", "old-owner", "new-keeper", "1.14.0",
            appChanged: true, keeperChanged: true);
        MakeCandidateRootDiffer(candidate);
        var events = new List<string>();
        var combined = new CombinedUpdateExecutor(install.Root,
            CreateOwnerExecutor(install.Root, events), CreateAppExecutor(install.Root, events),
            (_, _, _) => Task.CompletedTask,
            () => throw new InvalidOperationException("finalization failed after activation"),
            _ => Task.CompletedTask);

        var outcome = await combined.ExecuteCombinedAsync(candidate.Manifest, candidate.Root,
            Request(candidate), Identity(install.Root, "Owner", "RouterBalancing.SocketOwner.exe"),
            Identity(install.Root, "App", "router-balancing.exe"), CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
        Assert.DoesNotContain("app-stop", events);
        // Failure trước mọi stage ghi bundle: install nguyên vẹn kể cả root.
        Assert.Equal("root", File.ReadAllText(Path.Combine(install.Root, "router-balancing.exe")));
        GenerationBundleManifestLoader.LoadAndValidate(install.Root, "1.13.5", "win-x64");
    }

    [Fact]
    public async Task ExecuteCombined_MissingComponentKind_IsRejectedBeforeAnyStage()
    {
        var install = CreateLayout("old-app", "old-owner", "old-keeper", "1.13.5");
        var candidate = CreateLayout("new-app", "new-owner", "old-keeper", "1.14.0",
            appChanged: true, ownerChanged: true);
        candidate.Manifest.Components.Remove(candidate.Manifest.Components.Single(component =>
            component.Kind == ComponentKind.Keeper));
        File.WriteAllText(Path.Combine(candidate.Root, "component-manifest.json"), JsonSerializer.Serialize(candidate.Manifest));
        WriteBundle(candidate.Root, "1.14.0");
        var events = new List<string>();
        var combined = new CombinedUpdateExecutor(install.Root,
            CreateOwnerExecutor(install.Root, events), CreateAppExecutor(install.Root, events),
            (_, _, _) => throw new InvalidOperationException("Keeper must not run"),
            () => throw new InvalidOperationException("Keeper must not run"),
            _ => throw new InvalidOperationException("Launch finalizer must not run"));

        await Assert.ThrowsAsync<InvalidDataException>(() => combined.ExecuteCombinedAsync(candidate.Manifest,
            candidate.Root, Request(candidate), Identity(install.Root, "Owner", "RouterBalancing.SocketOwner.exe"),
            Identity(install.Root, "App", "router-balancing.exe"), CancellationToken.None));

        Assert.Empty(events);
    }

    [Fact]
    public async Task ExecuteCombined_KeeperDriftsAfterHandoff_ReturnsRecoveryRequired()
    {
        var install = CreateLayout("old-app", "old-owner", "old-keeper", "1.13.5");
        var candidate = CreateLayout("old-app", "new-owner", "new-keeper", "1.14.0",
            ownerChanged: true, keeperChanged: true);
        MakeCandidateRootDiffer(candidate);
        var events = new List<string>();
        var combined = new CombinedUpdateExecutor(install.Root,
            CreateOwnerExecutor(install.Root, events), CreateAppExecutor(install.Root, events),
            (_, _, _) => Task.CompletedTask,
            () =>
            {
                File.WriteAllText(Path.Combine(candidate.Root, "Keeper", "RouterBalancing.Keeper.exe"), "drifted-keeper");
                return Task.CompletedTask;
            },
            _ => Task.CompletedTask);

        var outcome = await combined.ExecuteCombinedAsync(candidate.Manifest, candidate.Root,
            Request(candidate), Identity(install.Root, "Owner", "RouterBalancing.SocketOwner.exe"),
            Identity(install.Root, "App", "router-balancing.exe"), CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
        Assert.Equal("old-keeper", File.ReadAllText(Path.Combine(install.Root, "Keeper", "RouterBalancing.Keeper.exe")));
        // Owner đã commit nhưng keeper drift → bundle hybrid được restore; root install vẫn bất biến.
        Assert.Equal("root", File.ReadAllText(Path.Combine(install.Root, "router-balancing.exe")));
        GenerationBundleManifestLoader.LoadAndValidate(install.Root, "1.14.0", "win-x64");
    }

    [Fact]
    public async Task ExecuteCombined_LaunchFinalizerFailure_PreservesKeeperRecoveryBackup()
    {
        var install = CreateLayout("old-app", "old-owner", "old-keeper", "1.13.5");
        var candidate = CreateLayout("old-app", "new-owner", "new-keeper", "1.14.0",
            ownerChanged: true, keeperChanged: true);
        MakeCandidateRootDiffer(candidate);
        var events = new List<string>();
        var combined = new CombinedUpdateExecutor(install.Root,
            CreateOwnerExecutor(install.Root, events), CreateAppExecutor(install.Root, events),
            (_, _, _) => Task.CompletedTask, () => Task.CompletedTask,
            _ => throw new IOException("launch record write failed"));

        var outcome = await combined.ExecuteCombinedAsync(candidate.Manifest, candidate.Root,
            Request(candidate), Identity(install.Root, "Owner", "RouterBalancing.SocketOwner.exe"),
            Identity(install.Root, "App", "router-balancing.exe"), CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
        var work = Assert.Single(Directory.GetDirectories(_root, ".rb-combined-update-*"));
        Assert.Equal("old-keeper", File.ReadAllText(Path.Combine(work, "Keeper-old", "RouterBalancing.Keeper.exe")));
        // Finalizer fail sau khi component đã commit: root install vẫn bất biến, bundle nhất quán.
        Assert.Equal("root", File.ReadAllText(Path.Combine(install.Root, "router-balancing.exe")));
        GenerationBundleManifestLoader.LoadAndValidate(install.Root, "1.14.0", "win-x64");
    }

    [Fact]
    public async Task ExecuteCombined_OwnerAppRequestMismatch_IsRejectedBeforeOwner()
    {
        var install = CreateLayout("old-app", "old-owner", "old-keeper", "1.13.5");
        var candidate = CreateLayout("new-app", "new-owner", "old-keeper", "1.14.0",
            appChanged: true, ownerChanged: true);
        var request = Request(candidate);
        request.FinalDirectory = install.Root;
        var events = new List<string>();
        var combined = new CombinedUpdateExecutor(install.Root,
            CreateOwnerExecutor(install.Root, events), CreateAppExecutor(install.Root, events),
            (_, _, _) => throw new InvalidOperationException("Keeper must not run"),
            () => throw new InvalidOperationException("Keeper must not run"), _ => Task.CompletedTask);

        await Assert.ThrowsAsync<InvalidDataException>(() => combined.ExecuteCombinedAsync(candidate.Manifest,
            candidate.Root, request, Identity(install.Root, "Owner", "RouterBalancing.SocketOwner.exe"),
            Identity(install.Root, "App", "router-balancing.exe"), CancellationToken.None));

        Assert.Empty(events);
    }

    private static OwnerUpdateExecutor CreateOwnerExecutor(string install, List<string> events,
        bool failFirstStart = false)
    {
        var starts = 0;
        var backend = new ComponentBackendEvidence(101, 202, "127.0.0.1:5280");
        return new OwnerUpdateExecutor(install, 5280,
            (start, _, capture, _) =>
            {
                starts++;
                if (failFirstStart && starts == 1) throw new TimeoutException("Owner not ready");
                events.Add("owner-start");
                Capture(start, capture);
                return Task.FromResult(Environment.ProcessId);
            },
            (_, _) => { events.Add("owner-stop"); return Task.CompletedTask; },
            _ => Task.FromResult(Reconnect()),
            () => Task.FromResult(new RouterBalancing.Contracts.Keeper.V1.Acknowledgement()),
            _ => Task.FromResult(backend));
    }

    private static ComponentUpdateExecutor CreateAppExecutor(string install, List<string> events,
        bool failFirstStart = false)
    {
        var starts = 0;
        var backend = new ComponentBackendEvidence(101, 202, "127.0.0.1:5280");
        return new ComponentUpdateExecutor(install,
            (start, capture, _) =>
            {
                starts++;
                if (failFirstStart && starts == 1) throw new TimeoutException("App not ready");
                events.Add("app-start");
                Capture(start, capture);
                return Task.FromResult(Environment.ProcessId);
            },
            (_, _) => { events.Add("app-stop"); return Task.CompletedTask; },
            _ => Task.FromResult(backend));
    }

    private static void Capture(ProcessStartInfo start, Action<ComponentProcessIdentity> capture)
    {
        using var current = Process.GetCurrentProcess();
        capture(new ComponentProcessIdentity(current.Id, current.StartTime.ToUniversalTime().Ticks, start.FileName));
    }

    private static GenerationBootstrap Reconnect() => new("pipe-" + Guid.NewGuid().ToString("N"), Guid.NewGuid(),
        Convert.ToBase64String(new byte[32]), DateTime.UtcNow.Ticks, ReleaseId: "1.13.5");

    private static PrepareHandoffRequest Request(Layout candidate) => new()
    {
        ReleaseId = candidate.Manifest.ReleaseId,
        FinalDirectory = candidate.Root,
        PackagePath = candidate.Root + ".zip",
        SignaturePath = candidate.Root + ".zip.sig",
        PublicKeyBase64 = "test-key",
    };

    private static ComponentProcessIdentity Identity(string root, string component, string executable) =>
        new(303, 404, Path.Combine(root, component, executable));

    private Layout CreateLayout(string app, string owner, string keeper, string releaseId,
        bool appChanged = false, bool ownerChanged = false, bool keeperChanged = false)
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        foreach (var directory in new[] { "App", "Owner", "Keeper" })
            Directory.CreateDirectory(Path.Combine(root, directory));
        File.WriteAllText(Path.Combine(root, "router-balancing.exe"), "root");
        File.WriteAllText(Path.Combine(root, "App", "router-balancing.exe"), app);
        File.WriteAllText(Path.Combine(root, "Owner", "RouterBalancing.SocketOwner.exe"), owner);
        File.WriteAllText(Path.Combine(root, "Keeper", "RouterBalancing.Keeper.exe"), keeper);
        foreach (var relative in new[]
        {
            "App/hostfxr.dll", "App/router-balancing.runtimeconfig.json",
            "Keeper/hostfxr.dll", "Keeper/RouterBalancing.Keeper.runtimeconfig.json",
            "router-balancing.runtimeconfig.json", "hostfxr.dll",
        })
        {
            File.WriteAllText(Path.Combine(root, relative), "same");
        }
        var manifest = CreateManifest(root, releaseId, appChanged, ownerChanged, keeperChanged);
        File.WriteAllText(Path.Combine(root, "component-manifest.json"), JsonSerializer.Serialize(manifest));
        WriteBundle(root, releaseId);
        return new Layout(root, manifest);
    }

    private static ComponentUpdateManifest CreateManifest(string root, string releaseId,
        bool appChanged, bool ownerChanged, bool keeperChanged)
    {
        var manifest = new ComponentUpdateManifest
        {
            ReleaseId = releaseId,
            ProtocolMajor = 1,
            ProtocolMinorMinimum = 0,
            ProtocolMinorMaximum = 0,
        };
        Add(ComponentKind.App, appChanged);
        Add(ComponentKind.Owner, ownerChanged);
        Add(ComponentKind.Keeper, keeperChanged);
        return manifest;

        void Add(ComponentKind kind, bool changed)
        {
            var prefix = kind + "/";
            var files = Directory.EnumerateFiles(Path.Combine(root, kind.ToString()), "*", SearchOption.AllDirectories)
                .Select(path => new ComponentFile(prefix + Path.GetRelativePath(Path.Combine(root, kind.ToString()), path)
                    .Replace('\\', '/'), Hash(path))).ToList();
            manifest.Components.Add(new ComponentPayload(kind, changed,
                changed ? releaseId : "1.13.5", files));
        }
    }

    private static void WriteBundle(string root, string releaseId)
    {
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !path.Equals(Path.Combine(root, "bundle.json"), StringComparison.OrdinalIgnoreCase))
            .Select(path => new
            {
                path = Path.GetRelativePath(root, path).Replace('\\', '/'),
                sha256 = Hash(path),
            }).ToArray();
        File.WriteAllText(Path.Combine(root, "bundle.json"), JsonSerializer.Serialize(new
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

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    // Root bootstrap thuộc install (rebuild mỗi release nên hash không bao giờ khớp) — làm candidate
    // có root khác để mọi failure path chứng minh root install được giữ nguyên, không bị ghi đè.
    private static void MakeCandidateRootDiffer(Layout candidate)
    {
        File.WriteAllText(Path.Combine(candidate.Root, "router-balancing.exe"), "candidate-root");
        WriteBundle(candidate.Root, "1.14.0");
    }

    private sealed record Layout(string Root, ComponentUpdateManifest Manifest);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
