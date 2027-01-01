using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.Core.Update;
using RouterBalancing.Updater;

namespace router_balancing_test.Update;

public sealed class ComponentUpdateExecutorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-component-executor-").FullName;

    [Fact]
    public async Task ExecuteAppOnly_SwapsOnlyAppAndKeepsBackendEvidence()
    {
        var install = CreateLayout("old-app", "1.13.5");
        var candidate = CreateLayout("new-app", "1.14.0");
        var runner = new FakeProcessRunner();
        var stops = new List<ComponentProcessIdentity>();
        var backend = new ComponentBackendEvidence(101, 202, "127.0.0.1:5280");
        var backendReads = 0;
        var progress = new UpdateProgressReporter();
        var executor = new ComponentUpdateExecutor(install, runner.StartAppAndWaitAsync,
            (identity, _) => { stops.Add(identity); return Task.CompletedTask; },
            _ => { backendReads++; return Task.FromResult(backend); }, progress);
        var app = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "App", "router-balancing.exe"));

        var outcome = await executor.ExecuteAppOnlyAsync(CreateManifest(candidate, "1.14.0"),
            candidate, app, CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.Committed, outcome);
        Assert.Equal(2, backendReads);
        Assert.Equal("new-app", File.ReadAllText(Path.Combine(install, "App", "router-balancing.exe")));
        Assert.Equal("owner", File.ReadAllText(Path.Combine(install, "Owner", "RouterBalancing.SocketOwner.exe")));
        Assert.Equal("keeper", File.ReadAllText(Path.Combine(install, "Keeper", "RouterBalancing.Keeper.exe")));
        Assert.Equal(app, Assert.Single(stops));
        Assert.Equal(Path.Combine(install, "App", "router-balancing.exe"),
            Assert.Single(runner.StartCommands).FileName);
        Assert.Equal("1.14.0", GenerationPackageInspector.ValidateCurrentPayload(install).ReleaseId);
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(install)!, ".rb-app-update-*"));
        Assert.Contains("ComponentUpdate", progress.Events.Select(entry => entry.Phase));
        Assert.Contains("Readiness", progress.Events.Select(entry => entry.Phase));
    }

    [Fact]
    public async Task ExecuteAppOnly_CandidateRootDiffersFromInstall_KeepsInstallRootAndCommits()
    {
        var install = CreateLayout("old-app", "1.13.5");
        var candidate = CreateLayout("new-app", "1.14.0");
        // Root bootstrap rebuild mỗi release (SourceRevisionId + ký) nên hash không bao giờ khớp —
        // App-only update phải giữ root install thay vì từ chối package (narrowing ValidateComponents).
        File.WriteAllText(Path.Combine(candidate, "router-balancing.exe"), "candidate-root");
        WriteBundle(candidate, "1.14.0");
        var runner = new FakeProcessRunner();
        var backend = new ComponentBackendEvidence(101, 202, "127.0.0.1:5280");
        var executor = new ComponentUpdateExecutor(install, runner.StartAppAndWaitAsync,
            (_, _) => Task.CompletedTask, _ => Task.FromResult(backend));
        var app = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "App", "router-balancing.exe"));

        var outcome = await executor.ExecuteAppOnlyAsync(CreateManifest(candidate, "1.14.0"),
            candidate, app, CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.Committed, outcome);
        // Bytes root install bất biến — root candidate không bao giờ được ghi.
        Assert.Equal("root-launcher", File.ReadAllText(Path.Combine(install, "router-balancing.exe")));
        Assert.Equal("new-app", File.ReadAllText(Path.Combine(install, "App", "router-balancing.exe")));
        // Bundle install recompute mô tả disk install: entry root có hash == root CŨ trên disk (không
        // phải root candidate); entry App khớp bundle candidate đã ký.
        var installBundle = GenerationPackageInspector.ValidateCurrentPayload(install);
        var rootEntry = installBundle.Files.Single(file => file.Path == "router-balancing.exe");
        Assert.Equal(Hash(Path.Combine(install, "router-balancing.exe")), rootEntry.Sha256);
        Assert.NotEqual(Hash(Path.Combine(candidate, "router-balancing.exe")), rootEntry.Sha256);
        Assert.Equal(Hash(Path.Combine(candidate, "App", "router-balancing.exe")),
            installBundle.Files.Single(file => file.Path == "App/router-balancing.exe").Sha256);
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(install)!, ".rb-app-update-*"));
    }

    [Fact]
    public async Task ExecuteAppOnly_NoCurrentAppProcess_StartsCandidateWithoutPathBasedStop()
    {
        var install = CreateLayout("old-app", "1.13.5");
        var candidate = CreateLayout("new-app", "1.14.0");
        var runner = new FakeProcessRunner();
        var stops = new List<ComponentProcessIdentity>();
        var backend = new ComponentBackendEvidence(101, 202, "127.0.0.1:5280");
        var executor = new ComponentUpdateExecutor(install, runner.StartAppAndWaitAsync,
            (identity, _) => { stops.Add(identity); return Task.CompletedTask; },
            _ => Task.FromResult(backend));
        var noCurrentApp = new ComponentProcessIdentity(0, 0,
            Path.Combine(install, "App", "router-balancing.exe"));

        var outcome = await executor.ExecuteAppOnlyAsync(CreateManifest(candidate, "1.14.0"),
            candidate, noCurrentApp, CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.Committed, outcome);
        Assert.Empty(stops);
        Assert.Equal("new-app", File.ReadAllText(Path.Combine(install, "App", "router-balancing.exe")));
        Assert.Single(runner.StartCommands);
    }

    [Fact]
    public async Task ExecuteAppOnly_TransientAppLock_RetriesMoveAndCommits()
    {
        var install = CreateLayout("old-app", "1.13.5");
        var candidate = CreateLayout("new-app", "1.14.0");
        var runner = new FakeProcessRunner();
        var backend = new ComponentBackendEvidence(101, 202, "127.0.0.1:5280");
        var executor = new ComponentUpdateExecutor(install, runner.StartAppAndWaitAsync,
            (_, _) =>
            {
                var locked = new FileStream(Path.Combine(install, "App", "router-balancing.exe"),
                    FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(400);
                    locked.Dispose();
                });
                return Task.CompletedTask;
            },
            _ => Task.FromResult(backend));
        var app = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "App", "router-balancing.exe"));

        var outcome = await executor.ExecuteAppOnlyAsync(CreateManifest(candidate, "1.14.0"),
            candidate, app, CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.Committed, outcome);
        Assert.Equal("new-app", File.ReadAllText(Path.Combine(install, "App", "router-balancing.exe")));
    }

    [Fact]
    public async Task ExecuteAppOnly_ReadinessFailure_RestoresOldAppAndManifest()
    {
        var install = CreateLayout("old-app", "1.13.5");
        var candidate = CreateLayout("new-app", "1.14.0");
        var runner = new FakeProcessRunner { StartException = new TimeoutException("not ready") };
        var backend = new ComponentBackendEvidence(101, 202, "127.0.0.1:5280");
        var executor = new ComponentUpdateExecutor(install, runner.StartAppAndWaitAsync,
            (_, _) => Task.CompletedTask, _ => Task.FromResult(backend));
        var app = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "App", "router-balancing.exe"));

        var outcome = await executor.ExecuteAppOnlyAsync(CreateManifest(candidate, "1.14.0"),
            candidate, app, CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
        Assert.NotNull(executor.LastError);
        Assert.Contains("not ready", executor.LastError.Message);
        Assert.Equal("old-app", File.ReadAllText(Path.Combine(install, "App", "router-balancing.exe")));
        Assert.Equal("1.13.5", GenerationPackageInspector.ValidateCurrentPayload(install).ReleaseId);
        Assert.Equal(2, runner.StartCommands.Count);
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(install)!, ".rb-app-update-*"));
    }

    [Fact]
    public async Task ExecuteAppOnly_ReadinessFailure_StopsSpawnedCandidateBeforeRestore()
    {
        var install = CreateLayout("old-app", "1.13.5");
        var candidate = CreateLayout("new-app", "1.14.0");
        var runner = new FakeProcessRunner
        {
            StartException = new TimeoutException("not ready"),
            SpawnCandidateOnFirstStart = true,
        };
        var backend = new ComponentBackendEvidence(101, 202, "127.0.0.1:5280");
        var stops = new List<ComponentProcessIdentity>();
        var executor = new ComponentUpdateExecutor(install, runner.StartAppAndWaitAsync,
            (identity, cancellationToken) =>
            {
                stops.Add(identity);
                return ComponentUpdateProcess.StopAsync(identity, cancellationToken);
            }, _ => Task.FromResult(backend));
        var app = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "App", "router-balancing.exe"));
        try
        {
            var outcome = await executor.ExecuteAppOnlyAsync(CreateManifest(candidate, "1.14.0"),
                candidate, app, CancellationToken.None);

            Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
            Assert.NotNull(runner.CandidateProcess);
            Assert.True(stops.Count == 2,
                $"Unexpected stops: {string.Join(" | ", stops.Select(stop => $"{stop.ProcessId}:{stop.ExecutablePath}"))}");
            Assert.Equal(app, stops[0]);
            Assert.Equal(runner.CandidateProcess.Id, stops[^1].ProcessId);
            Assert.True(runner.CandidateProcess.WaitForExit(30_000),
                "Candidate did not exit within 30s after the completed rollback.");
        }
        finally
        {
            if (runner.CandidateProcess is not null)
            {
                if (!runner.CandidateProcess.HasExited) runner.CandidateProcess.Kill();
                runner.CandidateProcess.Dispose();
            }
        }
    }

    [Fact]
    public async Task ExecuteAppOnly_SecondMoveFails_RestoresBackup()
    {
        var install = CreateLayout("old-app", "1.13.5");
        var candidate = CreateLayout("new-app", "1.14.0");
        var runner = new FakeProcessRunner();
        var backend = new ComponentBackendEvidence(101, 202, "127.0.0.1:5280");
        var executor = new ComponentUpdateExecutor(install, runner.StartAppAndWaitAsync,
            (_, _) =>
            {
                var work = Directory.GetDirectories(Path.GetDirectoryName(install)!, ".rb-app-update-*").Single();
                Directory.Delete(Path.Combine(work, "App-new"), recursive: true);
                return Task.CompletedTask;
            },
            _ => Task.FromResult(backend));
        var app = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "App", "router-balancing.exe"));

        var outcome = await executor.ExecuteAppOnlyAsync(CreateManifest(candidate, "1.14.0"),
            candidate, app, CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
        Assert.Equal("old-app", File.ReadAllText(Path.Combine(install, "App", "router-balancing.exe")));
    }

    [Fact]
    public async Task ExecuteAppOnly_DiskManifestDiffersFromPlan_IsRejectedBeforeStoppingApp()
    {
        var install = CreateLayout("old-app", "1.13.5");
        var candidate = CreateLayout("new-app", "1.14.0");
        var manifestPath = Path.Combine(candidate, "component-manifest.json");
        var disk = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        disk["ProtocolMajor"] = 2;
        File.WriteAllText(manifestPath, disk.ToJsonString());
        WriteBundle(candidate, "1.14.0");
        var runner = new FakeProcessRunner();
        var stopped = false;
        var backend = new ComponentBackendEvidence(101, 202, "127.0.0.1:5280");
        var executor = new ComponentUpdateExecutor(install, runner.StartAppAndWaitAsync,
            (_, _) => { stopped = true; return Task.CompletedTask; }, _ => Task.FromResult(backend));
        var app = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "App", "router-balancing.exe"));

        await Assert.ThrowsAsync<InvalidDataException>(() => executor.ExecuteAppOnlyAsync(
            CreateManifest(candidate, "1.14.0"), candidate, app, CancellationToken.None));

        Assert.False(stopped);
        Assert.Empty(runner.StartCommands);
    }

    [Fact]
    public async Task ExecuteAppOnly_DuplicateComponentFile_IsRejectedBeforeStoppingApp()
    {
        var install = CreateLayout("old-app", "1.13.5");
        var candidate = CreateLayout("new-app", "1.14.0");
        var manifest = CreateManifest(candidate, "1.14.0");
        manifest.Components[0].Files[1] = manifest.Components[0].Files[0];
        var runner = new FakeProcessRunner();
        var stopped = false;
        var backend = new ComponentBackendEvidence(101, 202, "127.0.0.1:5280");
        var executor = new ComponentUpdateExecutor(install, runner.StartAppAndWaitAsync,
            (_, _) => { stopped = true; return Task.CompletedTask; }, _ => Task.FromResult(backend));
        var app = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "App", "router-balancing.exe"));

        await Assert.ThrowsAsync<InvalidDataException>(() => executor.ExecuteAppOnlyAsync(
            manifest, candidate, app, CancellationToken.None));

        Assert.False(stopped);
        Assert.Empty(runner.StartCommands);
    }

    [Fact]
    public async Task ExecuteAppOnly_CandidateChangesBackend_IsRejectedBeforeStoppingApp()
    {
        var install = CreateLayout("old-app", "1.13.5");
        var candidate = CreateLayout("new-app", "1.14.0", ownerText: "different-owner");
        var runner = new FakeProcessRunner();
        var stopped = false;
        var backend = new ComponentBackendEvidence(101, 202, "127.0.0.1:5280");
        var executor = new ComponentUpdateExecutor(install, runner.StartAppAndWaitAsync,
            (_, _) => { stopped = true; return Task.CompletedTask; }, _ => Task.FromResult(backend));
        var app = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "App", "router-balancing.exe"));

        await Assert.ThrowsAsync<InvalidDataException>(() => executor.ExecuteAppOnlyAsync(
            CreateManifest(candidate, "1.14.0"), candidate, app, CancellationToken.None));

        Assert.False(stopped);
        Assert.Empty(runner.StartCommands);
        Assert.Equal("old-app", File.ReadAllText(Path.Combine(install, "App", "router-balancing.exe")));
    }

    [Fact]
    public async Task StopAsync_IdentityMatches_StopsExpectedProcess()
    {
        using var app = new DummyAppDirProcess();
        using var process = Process.GetProcessById(app.Id);
        var identity = new ComponentProcessIdentity(app.Id,
            process.StartTime.ToUniversalTime().Ticks, app.ExePath);

        try
        {
            await ComponentUpdateProcess.StopAsync(identity, CancellationToken.None);
        }
        catch (InvalidDataException ex)
        {
            using var actual = Process.GetProcessById(app.Id);
            throw new InvalidDataException(
                $"Expected ticks={identity.StartedUtcTicks}, exe={identity.ExecutablePath}; " +
                $"actual ticks={actual.StartTime.ToUniversalTime().Ticks}, exe={actual.MainModule?.FileName}", ex);
        }

        Assert.True(app.WaitForExit(5000));
    }

    [Fact]
    public async Task StopAsync_StartTimeMismatch_LeavesProcessAlive()
    {
        using var app = new DummyAppDirProcess();
        using var process = Process.GetProcessById(app.Id);
        var identity = new ComponentProcessIdentity(app.Id,
            process.StartTime.ToUniversalTime().Ticks + 1, app.ExePath);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ComponentUpdateProcess.StopAsync(identity, CancellationToken.None));

        Assert.False(app.HasExited);
    }

    [Fact]
    public async Task StartAppAndWaitAsync_ReadinessTimeout_CapturesIdentityAndStopsCandidate()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var start = new ProcessStartInfo
        {
            FileName = "pwsh",
            Arguments = "-NoProfile -Command \"Start-Sleep -Seconds 60\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = Path.Combine(Path.GetTempPath(), "rb-webview-runtime");
        ComponentProcessIdentity? captured = null;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ComponentUpdateProcess.StartAppAndWaitAsync(start,
                identity => captured = identity, timeout.Token));

        Assert.NotNull(captured);
        Assert.Equal(Path.Combine(Path.GetTempPath(), "rb-webview-runtime", "webview2"),
            start.Environment["WEBVIEW2_USER_DATA_FOLDER"]);
        var stillRunning = false;
        try
        {
            using var process = Process.GetProcessById(captured.ProcessId);
            stillRunning = !process.HasExited;
        }
        catch (ArgumentException)
        {
            // Process đã exit và không còn PID để tra.
        }
        Assert.False(stillRunning);
    }

    [Fact]
    public async Task ExecuteAppOnly_BackendEvidenceChanges_ReturnsRecoveryRequiredAndRestoresApp()
    {
        var install = CreateLayout("old-app", "1.13.5");
        var candidate = CreateLayout("new-app", "1.14.0");
        var runner = new FakeProcessRunner();
        var baseline = new ComponentBackendEvidence(101, 202, "127.0.0.1:5280");
        var reads = 0;
        var stops = new List<ComponentProcessIdentity>();
        var executor = new ComponentUpdateExecutor(install, runner.StartAppAndWaitAsync,
            (identity, _) => { stops.Add(identity); return Task.CompletedTask; },
            _ => Task.FromResult(++reads == 2 ? baseline with { PublicSocket = "127.0.0.1:9999" } : baseline));
        var app = new ComponentProcessIdentity(303, 404,
            Path.Combine(install, "App", "router-balancing.exe"));

        var outcome = await executor.ExecuteAppOnlyAsync(CreateManifest(candidate, "1.14.0"),
            candidate, app, CancellationToken.None);

        Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
        Assert.Equal("old-app", File.ReadAllText(Path.Combine(install, "App", "router-balancing.exe")));
        Assert.Equal(2, stops.Count);
        Assert.Equal(2, runner.StartCommands.Count);
    }

    [Fact]
    public async Task StopAsync_ExecutableMismatch_LeavesProcessAlive()
    {
        using var app = new DummyAppDirProcess();
        using var process = Process.GetProcessById(app.Id);
        var identity = new ComponentProcessIdentity(app.Id,
            process.StartTime.ToUniversalTime().Ticks, Path.Combine(app.Dir, "other.exe"));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ComponentUpdateProcess.StopAsync(identity, CancellationToken.None));

        Assert.False(app.HasExited);
    }

    [Fact]
    public async Task StopAsync_AppHasBackendChild_StopsOnlyAppProcess()
    {
        var childIdPath = Path.Combine(_root, "backend-child.pid");
        var start = new ProcessStartInfo { FileName = "pwsh", UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("$child = Start-Process pwsh -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 60' -PassThru; " +
            $"Set-Content -LiteralPath '{childIdPath.Replace("'", "''")}' -Value $child.Id; Start-Sleep -Seconds 60");
        using var parent = Process.Start(start) ?? throw new InvalidOperationException("Cannot start App fixture.");
        Process? child = null;
        try
        {
            var childPid = 0;
            for (var attempt = 0; attempt < 100 && childPid == 0; attempt++)
            {
                try
                {
                    if (File.Exists(childIdPath))
                        int.TryParse(await File.ReadAllTextAsync(childIdPath), out childPid);
                }
                catch (IOException)
                {
                    // Set-Content có thể chưa nhả handle sau khi File.Exists đã thành công.
                }
                if (childPid == 0) await Task.Delay(50);
            }
            Assert.True(childPid > 0, "Backend child did not start or publish a readable PID.");
            child = Process.GetProcessById(childPid);
            var identity = new ComponentProcessIdentity(parent.Id,
                parent.StartTime.ToUniversalTime().Ticks, parent.MainModule!.FileName!);

            await ComponentUpdateProcess.StopAsync(identity, CancellationToken.None);

            Assert.True(parent.HasExited);
            Assert.False(child.HasExited, "App-only stop killed the backend child process.");
        }
        finally
        {
            if (child is not null)
            {
                if (!child.HasExited) child.Kill();
                child.Dispose();
            }
            if (!parent.HasExited) parent.Kill();
        }
    }

    private string CreateLayout(string appText, string releaseId, string ownerText = "owner")
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        Directory.CreateDirectory(Path.Combine(root, "App"));
        Directory.CreateDirectory(Path.Combine(root, "Owner"));
        Directory.CreateDirectory(Path.Combine(root, "Keeper"));
        File.WriteAllText(Path.Combine(root, "router-balancing.exe"), "root-launcher");
        File.WriteAllText(Path.Combine(root, "App", "router-balancing.exe"), appText);
        File.WriteAllText(Path.Combine(root, "Owner", "RouterBalancing.SocketOwner.exe"), ownerText);
        File.WriteAllText(Path.Combine(root, "Keeper", "RouterBalancing.Keeper.exe"), "keeper");
        foreach (var relative in new[]
        {
            "App/hostfxr.dll", "App/router-balancing.runtimeconfig.json",
            "Keeper/hostfxr.dll", "Keeper/RouterBalancing.Keeper.runtimeconfig.json",
            "router-balancing.runtimeconfig.json", "hostfxr.dll", "component-manifest.json",
        })
        {
            File.WriteAllText(Path.Combine(root, relative), relative == "component-manifest.json" ? releaseId : "same");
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
                file.GetProperty("sha256").GetString()!))
            .Where(file => file.Path.StartsWith("App/", StringComparison.Ordinal)).ToList();
        var manifest = new ComponentUpdateManifest
        {
            ReleaseId = releaseId,
            ProtocolMajor = 1,
            ProtocolMinorMinimum = 0,
            ProtocolMinorMaximum = 0,
        };
        manifest.Components.Add(new ComponentPayload(ComponentKind.App, true, releaseId, files));
        return manifest;
    }

    private static string Hash(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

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

    private sealed class FakeProcessRunner
    {
        public List<ProcessStartInfo> StartCommands { get; } = [];
        public Exception? StartException { get; init; }
        public bool SpawnCandidateOnFirstStart { get; init; }
        public Process? CandidateProcess { get; private set; }
        public async Task<int> StartAppAndWaitAsync(ProcessStartInfo startInfo,
            Action<ComponentProcessIdentity> captureIdentity, CancellationToken cancellationToken)
        {
            StartCommands.Add(startInfo);
            if (SpawnCandidateOnFirstStart && StartCommands.Count == 1)
            {
                CandidateProcess = Process.Start(new ProcessStartInfo
                {
                    FileName = "pwsh",
                    Arguments = "-NoProfile -Command \"Start-Sleep -Seconds 60\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                })!;
                var executable = await GetExecutablePathAsync(CandidateProcess);
                captureIdentity(new ComponentProcessIdentity(CandidateProcess.Id,
                    CandidateProcess.StartTime.ToUniversalTime().Ticks, executable));
            }
            else
            {
                using var current = Process.GetCurrentProcess();
                captureIdentity(new ComponentProcessIdentity(current.Id,
                    current.StartTime.ToUniversalTime().Ticks, startInfo.FileName));
            }
            if (StartException is not null && StartCommands.Count == 1) throw StartException;
            return Environment.ProcessId;
        }

        private static async Task<string> GetExecutablePathAsync(Process process)
        {
            for (var attempt = 0; attempt < 100; attempt++)
            {
                try
                {
                    if (process.MainModule?.FileName is { Length: > 0 } path) return path;
                }
                catch (InvalidOperationException) { }
                await Task.Delay(50);
            }
            throw new InvalidOperationException("Candidate image path did not become available.");
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
