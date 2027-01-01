using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.Core.Update;
using RouterBalancing.Updater;

namespace router_balancing_test.Update;

public sealed class OwnerUpdateExecutorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-owner-executor-").FullName;

    [Fact]
    public async Task ExecuteOwnerOnly_ReconnectsKeeperAndSwapsOnlyOwner()
    {
        var install = CreateLayout("old-owner");
        var candidate = CreateLayout("new-owner", releaseId: "1.14.0");
        var backend = new ComponentBackendEvidence(202, 101, "127.0.0.1:5280");
        var starts = new List<ProcessStartInfo>();
        var progress = new UpdateProgressReporter();
        var executor = new OwnerUpdateExecutor(install, 5280,
            (start, _, capture, _) =>
            {
                starts.Add(start);
                using var current = Process.GetCurrentProcess();
                capture(new ComponentProcessIdentity(current.Id, current.StartTime.ToUniversalTime().Ticks,
                    start.FileName));
                return Task.FromResult(current.Id);
            },
            (_, _) => Task.CompletedTask,
            _ => Task.FromResult(Reconnect()),
            () => Task.FromResult(new Acknowledgement()),
            _ => Task.FromResult(backend), progress: progress);
        var owner = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe"));

        var outcome = await executor.ExecuteOwnerOnlyAsync(CreateManifest(candidate, "1.14.0"),
            candidate, owner, CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.Committed, outcome);
        Assert.Equal("new-owner", File.ReadAllText(Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe")));
        Assert.Equal("app", File.ReadAllText(Path.Combine(install, "App", "router-balancing.exe")));
        Assert.Equal("keeper", File.ReadAllText(Path.Combine(install, "Keeper", "RouterBalancing.Keeper.exe")));
        Assert.Contains("--attach-keeper", Assert.Single(starts).ArgumentList);
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(install)!, ".rb-owner-update-*"));
        Assert.Contains("ComponentUpdate", progress.Events.Select(entry => entry.Phase));
        Assert.Contains("Readiness", progress.Events.Select(entry => entry.Phase));
        Assert.Equal("1.14.0", GenerationPackageInspector.ValidateCurrentPayload(install).ReleaseId);
    }

    [Fact]
    public async Task ExecuteOwnerOnly_StartFailure_RestoresOldOwner()
    {
        var install = CreateLayout("old-owner");
        var candidate = CreateLayout("new-owner", releaseId: "1.14.0");
        var backend = new ComponentBackendEvidence(202, 101, "127.0.0.1:5280");
        var starts = 0;
        var executor = new OwnerUpdateExecutor(install, 5280,
            (start, _, capture, _) =>
            {
                starts++;
                if (starts == 1) throw new TimeoutException("not ready");
                using var current = Process.GetCurrentProcess();
                capture(new ComponentProcessIdentity(current.Id, current.StartTime.ToUniversalTime().Ticks,
                    start.FileName));
                return Task.FromResult(current.Id);
            },
            (_, _) => Task.CompletedTask,
            _ => Task.FromResult(Reconnect()),
            () => Task.FromResult(new Acknowledgement()),
            _ => Task.FromResult(backend));
        var owner = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe"));

        var outcome = await executor.ExecuteOwnerOnlyAsync(CreateManifest(candidate, "1.14.0"),
            candidate, owner, CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
        Assert.Equal("old-owner", File.ReadAllText(Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe")));
        Assert.Equal("1.13.5", GenerationPackageInspector.ValidateCurrentPayload(install).ReleaseId);
        Assert.Equal(2, starts);
    }

    [Fact]
    public async Task ExecuteOwnerOnly_CandidateChangesKeeper_IsRejectedBeforeBegin()
    {
        var install = CreateLayout("old-owner");
        var candidate = CreateLayout("new-owner", keeperText: "different-keeper", releaseId: "1.14.0");
        var began = false;
        var backend = new ComponentBackendEvidence(202, 101, "127.0.0.1:5280");
        var executor = new OwnerUpdateExecutor(install, 5280,
            (_, _, _, _) => Task.FromResult(0), (_, _) => Task.CompletedTask,
            _ => { began = true; return Task.FromResult(Reconnect()); },
            () => Task.FromResult(new Acknowledgement()), _ => Task.FromResult(backend));
        var owner = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe"));

        await Assert.ThrowsAsync<InvalidDataException>(() => executor.ExecuteOwnerOnlyAsync(
            CreateManifest(candidate, "1.14.0"), candidate, owner, CancellationToken.None));

        Assert.False(began);
    }

    [Fact]
    public async Task ExecuteOwnerOnly_StopRejected_ResumesIngress()
    {
        var install = CreateLayout("old-owner");
        var candidate = CreateLayout("new-owner", releaseId: "1.14.0");
        var resumes = 0;
        var starts = 0;
        var stops = 0;
        var backend = new ComponentBackendEvidence(202, 101, "127.0.0.1:5280");
        var executor = new OwnerUpdateExecutor(install, 5280,
            (_, _, _, _) => { starts++; return Task.FromResult(0); },
            (_, _) => { stops++; throw new InvalidDataException("identity mismatch"); },
            _ => Task.FromResult(Reconnect()),
            () => { resumes++; return Task.FromResult(new Acknowledgement()); },
            _ => Task.FromResult(backend));
        var owner = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe"));

        var outcome = await executor.ExecuteOwnerOnlyAsync(CreateManifest(candidate, "1.14.0"),
            candidate, owner, CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
        Assert.Equal(1, resumes);
        Assert.Equal(0, starts);
        Assert.Equal(2, stops);
        Assert.Equal("old-owner", File.ReadAllText(Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe")));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(install)!, ".rb-owner-update-*"));
    }

    [Fact]
    public async Task ExecuteOwnerOnly_StopAfterKillCancellation_RestartsOldOwner()
    {
        var install = CreateLayout("old-owner");
        var candidate = CreateLayout("new-owner", releaseId: "1.14.0");
        var starts = 0;
        var stops = 0;
        var backend = new ComponentBackendEvidence(202, 101, "127.0.0.1:5280");
        var executor = new OwnerUpdateExecutor(install, 5280,
            (start, _, capture, _) =>
            {
                starts++;
                using var current = Process.GetCurrentProcess();
                capture(new ComponentProcessIdentity(current.Id, current.StartTime.ToUniversalTime().Ticks,
                    start.FileName));
                return Task.FromResult(current.Id);
            },
            (_, _) =>
            {
                stops++;
                if (stops == 1) throw new OperationCanceledException();
                return Task.CompletedTask;
            },
            _ => Task.FromResult(Reconnect()),
            () => Task.FromResult(new Acknowledgement()),
            _ => Task.FromResult(backend));
        var owner = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe"));

        var outcome = await executor.ExecuteOwnerOnlyAsync(CreateManifest(candidate, "1.14.0"),
            candidate, owner, CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
        Assert.Equal(1, starts);
        Assert.Equal(2, stops);
        Assert.Equal("old-owner", File.ReadAllText(Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe")));
    }

    [Fact]
    public async Task ExecuteOwnerOnly_StopFailsAfterNaturalExit_ReconcilesAndRestartsOldOwner()
    {
        var install = CreateLayout("old-owner");
        var candidate = CreateLayout("new-owner", releaseId: "1.14.0");
        var starts = 0;
        var stops = 0;
        var resumes = 0;
        var backend = new ComponentBackendEvidence(202, 101, "127.0.0.1:5280");
        var executor = new OwnerUpdateExecutor(install, 5280,
            (start, _, capture, _) =>
            {
                starts++;
                using var current = Process.GetCurrentProcess();
                capture(new ComponentProcessIdentity(current.Id, current.StartTime.ToUniversalTime().Ticks,
                    start.FileName));
                return Task.FromResult(current.Id);
            },
            (_, _) =>
            {
                stops++;
                if (stops == 1) throw new InvalidOperationException("process already exited");
                return Task.CompletedTask;
            },
            _ => Task.FromResult(Reconnect()),
            () => { resumes++; return Task.FromResult(new Acknowledgement()); },
            _ => Task.FromResult(backend));
        var owner = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe"));

        var outcome = await executor.ExecuteOwnerOnlyAsync(CreateManifest(candidate, "1.14.0"),
            candidate, owner, CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
        Assert.Equal(1, starts);
        Assert.Equal(2, stops);
        Assert.Equal(0, resumes);
        Assert.Equal("old-owner", File.ReadAllText(Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe")));
    }

    [Fact]
    public async Task ExecuteOwnerOnly_ProbeAndCleanupFailure_StillResumesIngress()
    {
        var install = CreateLayout("old-owner");
        var candidate = CreateLayout("new-owner", releaseId: "1.14.0");
        var resumes = 0;
        FileStream? stagingLock = null;
        var executor = new OwnerUpdateExecutor(install, 5280,
            (_, _, _, _) => Task.FromResult(0), (_, _) => Task.CompletedTask,
            _ =>
            {
                var work = Directory.GetDirectories(Path.GetDirectoryName(install)!, ".rb-owner-update-*").Single();
                stagingLock = new FileStream(Path.Combine(work, "Owner-new", "RouterBalancing.SocketOwner.exe"),
                    FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return Task.FromResult(Reconnect());
            },
            () => { resumes++; return Task.FromResult(new Acknowledgement()); },
            _ => throw new InvalidOperationException("backend probe"));
        var owner = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe"));

        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteOwnerOnlyAsync(
                CreateManifest(candidate, "1.14.0"), candidate, owner, CancellationToken.None));

            Assert.Equal("backend probe", error.Message);
            Assert.Equal(1, resumes);
        }
        finally
        {
            stagingLock?.Dispose();
        }
    }

    [Fact]
    public async Task ExecuteOwnerOnly_CandidateRootDiffersFromInstall_KeepsInstallRootAndCommits()
    {
        var install = CreateLayout("old-owner");
        var candidate = CreateLayout("new-owner", releaseId: "1.14.0");
        // Root bootstrap rebuild mỗi release nên hash luôn khác — owner-only phải giữ root install
        // thay vì từ chối package (bảo đảm equality root đã retire theo P1: root thuộc install).
        File.WriteAllText(Path.Combine(candidate, "router-balancing.exe"), "different-root");
        WriteBundle(candidate, "1.14.0");
        var began = false;
        var backend = new ComponentBackendEvidence(202, 101, "127.0.0.1:5280");
        var executor = new OwnerUpdateExecutor(install, 5280,
            (start, _, capture, _) =>
            {
                using var current = Process.GetCurrentProcess();
                capture(new ComponentProcessIdentity(current.Id, current.StartTime.ToUniversalTime().Ticks,
                    start.FileName));
                return Task.FromResult(current.Id);
            },
            (_, _) => Task.CompletedTask,
            _ => { began = true; return Task.FromResult(Reconnect()); },
            () => Task.FromResult(new Acknowledgement()), _ => Task.FromResult(backend));
        var owner = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe"));

        var outcome = await executor.ExecuteOwnerOnlyAsync(CreateManifest(candidate, "1.14.0"),
            candidate, owner, CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.Committed, outcome);
        Assert.True(began);
        // Bytes root install bất biến; bundle recompute mô tả disk install (root entry == root cũ,
        // không phải root candidate) và nhất quán để ValidateCurrentPayload pass.
        Assert.Equal("root", File.ReadAllText(Path.Combine(install, "router-balancing.exe")));
        Assert.Equal("new-owner", File.ReadAllText(Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe")));
        var manifest = GenerationPackageInspector.ValidateCurrentPayload(install);
        Assert.Equal("1.14.0", manifest.ReleaseId);
        var rootEntry = manifest.Files.Single(file => file.Path == "router-balancing.exe");
        Assert.Equal(Hash(Path.Combine(install, "router-balancing.exe")), rootEntry.Sha256);
        Assert.NotEqual(Hash(Path.Combine(candidate, "router-balancing.exe")), rootEntry.Sha256);
    }

    [Fact]
    public async Task ExecuteOwnerOnly_LanAccess_PreservesBindFlag()
    {
        var install = CreateLayout("old-owner");
        var candidate = CreateLayout("new-owner", releaseId: "1.14.0");
        var starts = new List<ProcessStartInfo>();
        var backend = new ComponentBackendEvidence(202, 101, "0.0.0.0:5280");
        var executor = new OwnerUpdateExecutor(install, 5280,
            (start, _, capture, _) =>
            {
                starts.Add(start);
                using var current = Process.GetCurrentProcess();
                capture(new ComponentProcessIdentity(current.Id, current.StartTime.ToUniversalTime().Ticks,
                    start.FileName));
                return Task.FromResult(current.Id);
            },
            (_, _) => Task.CompletedTask,
            _ => Task.FromResult(Reconnect()),
            () => Task.FromResult(new Acknowledgement()),
            _ => Task.FromResult(backend), lanAccess: true);
        var owner = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe"));

        var outcome = await executor.ExecuteOwnerOnlyAsync(CreateManifest(candidate, "1.14.0"),
            candidate, owner, CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.Committed, outcome);
        var start = Assert.Single(starts);
        Assert.Contains("--lan-access", start.ArgumentList);
        Assert.Contains("true", start.ArgumentList);
    }

    [Fact]
    public async Task ExecuteOwnerOnly_ReleasePublicKey_IsForwardedToCandidate()
    {
        var install = CreateLayout("old-owner");
        var candidate = CreateLayout("new-owner", releaseId: "1.14.0");
        var starts = new List<ProcessStartInfo>();
        var backend = new ComponentBackendEvidence(202, 101, "127.0.0.1:5280");
        var executor = new OwnerUpdateExecutor(install, 5280,
            (start, _, capture, _) =>
            {
                starts.Add(start);
                using var current = Process.GetCurrentProcess();
                capture(new ComponentProcessIdentity(current.Id, current.StartTime.ToUniversalTime().Ticks,
                    start.FileName));
                return Task.FromResult(current.Id);
            },
            (_, _) => Task.CompletedTask,
            _ => Task.FromResult(Reconnect()),
            () => Task.FromResult(new Acknowledgement()),
            _ => Task.FromResult(backend), releasePublicKey: "test-release-key");
        var owner = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe"));

        var outcome = await executor.ExecuteOwnerOnlyAsync(CreateManifest(candidate, "1.14.0"),
            candidate, owner, CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.Committed, outcome);
        Assert.Equal("test-release-key", Assert.Single(starts).Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"]);
    }

    private static string Hash(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static GenerationBootstrap Reconnect() => new("pipe-" + Guid.NewGuid().ToString("N"), Guid.NewGuid(),
        Convert.ToBase64String(new byte[32]), DateTime.UtcNow.Ticks, ReleaseId: "1.13.5");

    private string CreateLayout(string ownerText, string keeperText = "keeper", string releaseId = "1.13.5")
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        Directory.CreateDirectory(Path.Combine(root, "App"));
        Directory.CreateDirectory(Path.Combine(root, "Owner"));
        Directory.CreateDirectory(Path.Combine(root, "Keeper"));
        File.WriteAllText(Path.Combine(root, "router-balancing.exe"), "root");
        File.WriteAllText(Path.Combine(root, "App", "router-balancing.exe"), "app");
        File.WriteAllText(Path.Combine(root, "Owner", "RouterBalancing.SocketOwner.exe"), ownerText);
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
        WriteBundle(root, releaseId);
        File.WriteAllText(Path.Combine(root, "component-manifest.json"),
            JsonSerializer.Serialize(CreateManifest(root, releaseId)));
        WriteBundle(root, releaseId);
        return root;
    }

    private static ComponentUpdateManifest CreateManifest(string candidate, string releaseId)
    {
        using var bundle = JsonDocument.Parse(File.ReadAllText(Path.Combine(candidate, "bundle.json")));
        var files = bundle.RootElement.GetProperty("files").EnumerateArray()
            .Select(file => new ComponentFile(file.GetProperty("path").GetString()!,
                file.GetProperty("sha256").GetString()!)).ToArray();
        var manifest = new ComponentUpdateManifest
        {
            ReleaseId = releaseId,
            ProtocolMajor = 1,
            ProtocolMinorMinimum = 0,
            ProtocolMinorMaximum = 0,
        };
        manifest.Components.Add(new ComponentPayload(ComponentKind.App, false, "1.13.5",
            files.Where(file => file.Path.StartsWith("App/", StringComparison.Ordinal)).ToList()));
        manifest.Components.Add(new ComponentPayload(ComponentKind.Owner, true, "1.14.0",
            files.Where(file => file.Path.StartsWith("Owner/", StringComparison.Ordinal)).ToList()));
        manifest.Components.Add(new ComponentPayload(ComponentKind.Keeper, false, "1.13.5",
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
                sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(),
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

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
