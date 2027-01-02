using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.Core.Update;
using router_balancing.Services;

namespace router_balancing_test.Update;

public sealed class SupervisedUpdateAcceptanceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-supervised-acceptance-").FullName;

    [Fact(Explicit = true)]
    public async Task Supervisor_IncludedAppUpdaterCrash_RestoresPreviousAppAndOwnedHealth()
    {
        using var key = new TestSigningKey();
        var previous = await CreatePayloadAsync("1.12.4", ComponentKind.App);
        var candidate = await CreatePayloadAsync("1.14.0", ComponentKind.App);
        var current = Path.Combine(_root, "install");
        CopyDirectory(previous, current);
        var previousZip = ZipAndSign(previous, key);
        var candidateZip = ZipAndSign(candidate, key);
        await using var server = new PreviousReleaseServer(previousZip, key);
        var state = Path.Combine(_root, "state");
        var runtime = Path.Combine(state, "runtime");
        var supervisor = Path.Combine(_root, "supervisor");
        await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
            "RouterBalancing.Updater/RouterBalancing.Updater.csproj", supervisor, "Debug");
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(supervisor, "RouterBalancing.Updater.exe"),
            WorkingDirectory = supervisor,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
        start.Environment["ROUTER_BALANCING_PREVIOUS_PUBLIC_KEY"] = key.PublicKeyBase64;
        start.Environment["ROUTER_BALANCING_PREVIOUS_BASE_URI"] = server.BaseAddress.ToString();
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = state;
        start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = runtime;
        start.Environment["CRASH_PAYLOAD_ROOT"] = current;
        start.Environment["CRASH_RELEASE_ID"] = "1.14.0";
        AddArguments(start, "--supervise", "--zip", candidateZip, "--signature", candidateZip + ".sig",
            "--public-key", key.PublicKeyBase64, "--release-id", "1.14.0",
            "--staging-root", Path.Combine(_root, "staging"),
            "--generations-root", Path.Combine(_root, "Generations"),
            "--owner-role-directory", runtime, "--current-payload-root", current);

        var exit = await RunAsync(start);
        var outcome = JsonDocument.Parse(File.ReadAllText(Path.Combine(runtime, "supervised-update-result.json")));
        var previousApp = Path.Combine(current, "App", "router-balancing.exe");
        try
        {
            Assert.Equal(0, exit);
            Assert.Equal("RolledBack", outcome.RootElement.GetProperty("state").GetString());
            GenerationPackageInspector.ValidateCurrentPayload(current);
            var port = int.Parse(File.ReadAllText(Path.Combine(state, "legacy-health.port")));
            using var client = new HttpClient();
            var health = await client.GetAsync($"http://127.0.0.1:{port}/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }
        finally
        {
            StopExactProcess(previousApp);
        }
    }

    [Theory(Explicit = true)]
    [InlineData(ComponentKind.Owner)]
    [InlineData(ComponentKind.Keeper)]
    public async Task Supervisor_IncludedBackendUpdaterCrash_RestoresPreviousComponentAndAppReadiness(
        ComponentKind changedComponent)
    {
        using var candidateKey = new TestSigningKey();
        using var previousKey = new TestSigningKey();
        var previous = await CreatePayloadAsync("1.13.0", changedComponent);
        var candidate = await CreatePayloadAsync("1.14.0", changedComponent);
        var current = Path.Combine(_root, "install-" + changedComponent);
        CopyDirectory(previous, current);
        var previousZip = ZipAndSign(previous, previousKey);
        var candidateZip = ZipAndSign(candidate, candidateKey);
        await using var server = new PreviousReleaseServer(previousZip, previousKey);
        var state = Path.Combine(_root, "state-" + changedComponent);
        var runtime = Path.Combine(state, "runtime");
        var supervisor = Path.Combine(_root, "supervisor-" + changedComponent);
        await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
            "RouterBalancing.Updater/RouterBalancing.Updater.csproj", supervisor, "Debug");
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(supervisor, "RouterBalancing.Updater.exe"),
            WorkingDirectory = supervisor,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = candidateKey.PublicKeyBase64;
        start.Environment["ROUTER_BALANCING_PREVIOUS_PUBLIC_KEY"] = previousKey.PublicKeyBase64;
        start.Environment["ROUTER_BALANCING_PREVIOUS_BASE_URI"] = server.BaseAddress.ToString();
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = state;
        start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = runtime;
        start.Environment["ROUTER_BALANCING_TEST_READINESS_ONLY"] = "true";
        start.Environment["CRASH_PAYLOAD_ROOT"] = current;
        start.Environment["CRASH_RELEASE_ID"] = "1.14.0";
        start.Environment["CRASH_COMPONENT"] = changedComponent.ToString();
        AddArguments(start, "--supervise", "--zip", candidateZip, "--signature", candidateZip + ".sig",
            "--public-key", candidateKey.PublicKeyBase64, "--release-id", "1.14.0",
            "--staging-root", Path.Combine(_root, "staging-" + changedComponent),
            "--generations-root", Path.Combine(_root, "Generations-" + changedComponent),
            "--owner-role-directory", runtime, "--current-payload-root", current);

        var previousApp = Path.Combine(current, "App", "router-balancing.exe");
        try
        {
            var exit = await RunAsync(start);
            var outcome = JsonDocument.Parse(File.ReadAllText(Path.Combine(runtime, "supervised-update-result.json")));

            Assert.Equal(0, exit);
            Assert.Equal("RolledBack", outcome.RootElement.GetProperty("state").GetString());
            Assert.Equal("1.13.0", File.ReadAllText(Path.Combine(current,
                changedComponent.ToString(), changedComponent == ComponentKind.Owner
                    ? "RouterBalancing.SocketOwner.exe" : "RouterBalancing.Keeper.exe")));
            GenerationPackageInspector.ValidateCurrentPayload(current);
            Assert.True(File.Exists(Path.Combine(state, "legacy-state-directory.txt")));
        }
        finally
        {
            StopExactProcess(previousApp);
        }
    }

    [Fact(Explicit = true)]
    public async Task Supervisor_PreviousDownloadFailure_PreservesPayloadAndPreparedEvidence()
    {
        using var key = new TestSigningKey();
        var previous = await CreatePayloadAsync("1.12.4", ComponentKind.App);
        var candidate = await CreatePayloadAsync("1.14.0", ComponentKind.App);
        var current = Path.Combine(_root, "install-offline");
        CopyDirectory(previous, current);
        var candidateZip = ZipAndSign(candidate, key);
        var state = Path.Combine(_root, "state-offline");
        var runtime = Path.Combine(state, "runtime");
        var supervisor = Path.Combine(_root, "supervisor-offline");
        var stagingRoot = Path.Combine(_root, "staging-offline");
        await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
            "RouterBalancing.Updater/RouterBalancing.Updater.csproj", supervisor, "Debug");
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(supervisor, "RouterBalancing.Updater.exe"),
            WorkingDirectory = supervisor,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
        start.Environment["ROUTER_BALANCING_PREVIOUS_PUBLIC_KEY"] = key.PublicKeyBase64;
        start.Environment["ROUTER_BALANCING_PREVIOUS_BASE_URI"] = "http://127.0.0.1:1/";
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = state;
        start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = runtime;
        start.Environment["CRASH_PAYLOAD_ROOT"] = current;
        start.Environment["CRASH_RELEASE_ID"] = "1.14.0";
        start.Environment["CRASH_COMPONENT"] = "App";
        start.Environment["CRASH_MANIFEST_ONLY"] = "true";
        AddArguments(start, "--supervise", "--zip", candidateZip, "--signature", candidateZip + ".sig",
            "--public-key", key.PublicKeyBase64, "--release-id", "1.14.0",
            "--staging-root", stagingRoot, "--generations-root", Path.Combine(_root, "Generations-offline"),
            "--owner-role-directory", runtime, "--current-payload-root", current);

        var exit = await RunAsync(start);
        var outcome = JsonDocument.Parse(File.ReadAllText(Path.Combine(runtime, "supervised-update-result.json")));

        Assert.Equal(1, exit);
        Assert.Equal("RecoveryRequired", outcome.RootElement.GetProperty("state").GetString());
        Assert.Equal("1.14.0", JsonDocument.Parse(File.ReadAllText(
            Path.Combine(current, "bundle.json"))).RootElement.GetProperty("releaseId").GetString());
        Assert.Equal("1.14.0", JsonDocument.Parse(File.ReadAllText(
            Path.Combine(current, "component-manifest.json"))).RootElement.GetProperty("ReleaseId").GetString());
        var prepared = Assert.Single(Directory.GetDirectories(stagingRoot, "package-*"));
        Assert.True(File.Exists(Path.Combine(prepared, "component-manifest.json")));
        Assert.True(File.Exists(Path.Combine(prepared, "App", "RouterBalancing.Updater.exe")));
        var progress = new UpdateProgressReporter(Path.Combine(runtime, "update-progress.jsonl"));
        var phases = progress.Events.Select(entry => entry.Phase).ToArray();
        Assert.Contains("Verification", phases);
        Assert.Contains("Extraction", phases);
        Assert.Contains("IncludedUpdaterStarted", phases);
        Assert.Contains("Rollback", phases);
        Assert.Contains("RecoveryRequired", phases);
        Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, progress.TerminalOutcome);
    }

    [Fact(Explicit = true)]
    public async Task Supervisor_CombinedUpdateCrash_RestartsCurrentAppAfterRecovery()
    {
        // Regression production 2/1/2027: combined update fail → supervisor giết
        // App/Owner/Keeper (StopExactProcessesAsync) rồi ghi RecoveryRequired mà KHÔNG khởi
        // động lại gì → user bị bỏ với app chết; lần manual restart sau đó trượt readiness 60s
        // (flake known trên VM load) nên phải manual lần nữa. Combined recovery phải tự restart
        // app hiện tại (payload giữ nguyên) với readiness retry trước khi đầu hàng.
        using var key = new TestSigningKey();
        var previous = await CreatePayloadAsync("1.13.7", ComponentKind.App);
        var candidate = await CreatePayloadAsync("1.14.0", ComponentKind.App);
        // Combined: cả 3 component changed → changedKinds.Length != 1 → nhánh không-restore.
        // WriteManifest chạy lại sau khi đè manifest để bundle hash khớp nội dung mới.
        WriteComponentManifestAllChanged(candidate, "1.14.0");
        WriteManifest(candidate, "1.14.0");
        var current = Path.Combine(_root, "install-combined");
        CopyDirectory(previous, current);
        var candidateZip = ZipAndSign(candidate, key);
        var state = Path.Combine(_root, "state-combined");
        var runtime = Path.Combine(state, "runtime");
        var supervisor = Path.Combine(_root, "supervisor-combined");
        await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
            "RouterBalancing.Updater/RouterBalancing.Updater.csproj", supervisor, "Debug");
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(supervisor, "RouterBalancing.Updater.exe"),
            WorkingDirectory = supervisor,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
        start.Environment["ROUTER_BALANCING_PREVIOUS_PUBLIC_KEY"] = key.PublicKeyBase64;
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = state;
        start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = runtime;
        // App được restart chỉ cần ACK readiness qua pipe rồi ngủ vĩnh viễn (READINESS_ONLY).
        start.Environment["ROUTER_BALANCING_TEST_READINESS_ONLY"] = "true";
        start.Environment["CRASH_PAYLOAD_ROOT"] = current;
        start.Environment["CRASH_RELEASE_ID"] = "1.14.0";
        start.Environment["CRASH_COMPONENT"] = "App";
        start.Environment["CRASH_MANIFEST_ONLY"] = "true";
        AddArguments(start, "--supervise", "--zip", candidateZip, "--signature", candidateZip + ".sig",
            "--public-key", key.PublicKeyBase64, "--release-id", "1.14.0",
            "--staging-root", Path.Combine(_root, "staging-combined"),
            "--generations-root", Path.Combine(_root, "Generations-combined"),
            "--owner-role-directory", runtime, "--current-payload-root", current);

        var appExecutable = Path.Combine(current, "App", "router-balancing.exe");
        try
        {
            var exit = await RunAsync(start);
            var outcome = JsonDocument.Parse(File.ReadAllText(Path.Combine(runtime, "supervised-update-result.json")));

            Assert.Equal(1, exit);
            Assert.Equal("RecoveryRequired", outcome.RootElement.GetProperty("state").GetString());
            var progress = new UpdateProgressReporter(Path.Combine(runtime, "update-progress.jsonl"));
            var restart = Assert.Single(progress.Events, entry => entry.Phase == "RestartAfterRecovery");
            Assert.True(restart.Details!["restarted"]!.GetValue<bool>(),
                "App phải được restart (readiness ACK) sau combined recovery.");
            Assert.True(File.Exists(Path.Combine(state, "legacy-state-directory.txt")),
                "App đã chạy lại sau recovery — user không bị bỏ với app chết.");
            Assert.True(IsProcessAlive(appExecutable),
                "App phải còn sống sau khi supervisor thoát (READINESS_ONLY app ngủ vĩnh viễn).");
        }
        finally
        {
            StopExactProcess(appExecutable);
        }
    }

    private static bool IsProcessAlive(string executable)
    {
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
                    return !process.HasExited;
            }
            catch
            {
                // Process system/protected không đọc được MainModule — bỏ qua.
            }
            finally
            {
                process.Dispose();
            }
        }
        return false;
    }

    [Fact]
    public async Task Supervisor_PreflightFailureBeforeMutation_KeepsComponentsRunningAndReportsFailed()
    {
        // Regression cho bug 81BG: update combined fail trước mọi mutation (preflight)
        // từng bị supervisor hiểu nhầm là crash sau commit → giết App/Owner/Keeper đang
        // chạy bình thường → proxy chết, user không thấy lỗi ở đâu.
        using var key = new TestSigningKey();
        var current = Path.Combine(_root, "install-preflight");
        var candidate = Path.Combine(_root, "candidate-preflight");
        foreach (var root in new[] { current, candidate })
        {
            Directory.CreateDirectory(Path.Combine(root, "App"));
            Directory.CreateDirectory(Path.Combine(root, "Owner"));
            Directory.CreateDirectory(Path.Combine(root, "Keeper"));
            File.WriteAllText(Path.Combine(root, "router-balancing.exe"), "root");
            File.WriteAllText(Path.Combine(root, "router-balancing.runtimeconfig.json"), "root-config");
            File.WriteAllText(Path.Combine(root, "hostfxr.dll"), "host");
            File.WriteAllText(Path.Combine(root, "App", "router-balancing.exe"), "app");
            File.WriteAllText(Path.Combine(root, "App", "hostfxr.dll"), "host");
            File.WriteAllText(Path.Combine(root, "App", "router-balancing.runtimeconfig.json"), "app-config");
            File.WriteAllText(Path.Combine(root, "Owner", "RouterBalancing.SocketOwner.exe"), "owner");
            File.WriteAllText(Path.Combine(root, "Keeper", "RouterBalancing.Keeper.exe"), "keeper");
            File.WriteAllText(Path.Combine(root, "Keeper", "hostfxr.dll"), "host");
            File.WriteAllText(Path.Combine(root, "Keeper", "RouterBalancing.Keeper.runtimeconfig.json"),
                "keeper-config");
        }

        // Updater thật (framework-dependent) làm cả supervisor lẫn included child —
        // apphost cần cả publish output (exe + dll + deps) cạnh nó trong package.
        var updaterBin = Path.Combine(_root, "updater-bin");
        await PublishUpdaterAsync(updaterBin);
        foreach (var file in Directory.GetFiles(updaterBin, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(candidate, "App", Path.GetRelativePath(updaterBin, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
        WriteComponentManifestAllChanged(candidate, "1.14.0");
        WriteManifest(candidate, "1.14.0");
        var candidateZip = ZipAndSign(candidate, key);

        // Current payload phải có bundle.json hợp lệ — supervisor đọc releaseId hiện tại
        // trước khi launch child; dummy exes được thay bằng PING.EXE trước khi ghi manifest
        // để bundle hash khớp đúng những gì chạy thật.
        foreach (var relative in new[]
        {
            Path.Combine("App", "router-balancing.exe"),
            Path.Combine("Owner", "RouterBalancing.SocketOwner.exe"),
            Path.Combine("Keeper", "RouterBalancing.Keeper.exe"),
        })
        {
            File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "PING.EXE"),
                Path.Combine(current, relative), overwrite: true);
        }
        WriteComponentManifestAllChanged(current, "1.13.7");
        WriteManifest(current, "1.13.7");

        var runtime = Path.Combine(_root, "state-preflight", "runtime");
        Directory.CreateDirectory(runtime);

        // Dummy App/Owner/Keeper sống tại đúng các exe path mà recovery sẽ giết nếu
        // supervisor nhầm tưởng có mutation cần rollback.
        var dummies = new List<Process>();
        try
        {
            foreach (var relative in new[]
            {
                Path.Combine("App", "router-balancing.exe"),
                Path.Combine("Owner", "RouterBalancing.SocketOwner.exe"),
                Path.Combine("Keeper", "RouterBalancing.Keeper.exe"),
            })
            {
                var target = Path.Combine(current, relative);
                dummies.Add(Process.Start(new ProcessStartInfo(target, "-t 127.0.0.1")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }) ?? throw new InvalidOperationException("Cannot start dummy component process."));
            }

            var start = new ProcessStartInfo
            {
                FileName = Path.Combine(updaterBin, "RouterBalancing.Updater.exe"),
                WorkingDirectory = updaterBin,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            AddArguments(start, "--supervise", "--zip", candidateZip, "--signature", candidateZip + ".sig",
                "--public-key", key.PublicKeyBase64, "--release-id", "1.14.0",
                "--staging-root", Path.Combine(_root, "staging-preflight"),
                "--generations-root", Path.Combine(_root, "Generations-preflight"),
                "--owner-role-directory", runtime, "--current-payload-root", current);

            // Child fail ở preflight (Owner epoch chưa được cấp — không có Owner thật chạy),
            // tức là trước mọi mutation: không handoff, không backup, không commit.
            var exit = await RunAsync(start);

            Assert.NotEqual(0, exit);
            var outcome = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(runtime, "supervised-update-result.json")));
            Assert.Equal("Failed", outcome.RootElement.GetProperty("state").GetString());
            foreach (var dummy in dummies)
            {
                Assert.False(dummy.HasExited,
                    $"Component process {dummy.ProcessName} ({dummy.Id}) was killed despite a pre-mutation failure.");
            }
        }
        finally
        {
            // StopExactProcess kill + chờ exit để file handle nhả trước khi Dispose xóa temp.
            StopExactProcess(Path.Combine(current, "App", "router-balancing.exe"));
            StopExactProcess(Path.Combine(current, "Owner", "RouterBalancing.SocketOwner.exe"));
            StopExactProcess(Path.Combine(current, "Keeper", "RouterBalancing.Keeper.exe"));
            foreach (var dummy in dummies) dummy.Dispose();
        }
    }

    private static void WriteComponentManifestAllChanged(string root, string releaseId)
    {
        var manifest = new ComponentUpdateManifest
        {
            ReleaseId = releaseId,
            ProtocolMajor = 1,
            ProtocolMinorMinimum = 0,
            ProtocolMinorMaximum = 0,
        };
        foreach (var kind in new[] { ComponentKind.App, ComponentKind.Owner, ComponentKind.Keeper })
        {
            var directory = Path.Combine(root, kind.ToString());
            var prefix = kind + "/";
            var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(path => new ComponentFile(prefix + Path.GetRelativePath(directory, path).Replace('\\', '/'),
                    Hash(path))).ToList();
            manifest.Components.Add(new ComponentPayload(kind, true, releaseId, files));
        }
        File.WriteAllText(Path.Combine(root, "component-manifest.json"), JsonSerializer.Serialize(manifest));
    }

    private static async Task PublishUpdaterAsync(string output)
    {
        var repositoryRoot = LegacyReleasedUpdateAcceptanceTests.RepositoryRoot;
        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = repositoryRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("publish");
        start.ArgumentList.Add(Path.Combine(repositoryRoot, "RouterBalancing.Updater", "RouterBalancing.Updater.csproj"));
        // Self-contained: apphost của child cần hostfxr.dll thật cạnh exe trong package
        // (bundle bắt buộc App/hostfxr.dll; dummy text làm apphost fail 0x800700C1).
        AddArguments(start, "-c", "Debug", "-r", "win-x64", "--self-contained", "true", "-o", output);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start dotnet publish.");
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5));
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Publish failed: {await process.StandardError.ReadToEndAsync()}");
    }

    [Fact(Explicit = true)]
    public async Task GenerationalLauncher_Offline_RetainsOuterAndSupervisorEvidence()
    {
        var run = await RunGenerationalLauncherAsync(previousAvailable: false);

        Assert.False(run.Succeeded);
        Assert.Equal("RecoveryRequired", ReadSupervisedOutcome(run.RoleDirectory));
        var prepared = PreparedDirectories(run.StagingRoot);
        Assert.Equal(2, prepared.Length);
        Assert.All(prepared, path => Assert.True(File.Exists(Path.Combine(path, "component-manifest.json"))));
        var progress = new UpdateProgressReporter(Path.Combine(run.Runtime, "update-progress.jsonl"));
        var phases = progress.Events.Select(entry => entry.Phase).ToArray();
        Assert.Contains("Verification", phases);
        Assert.Contains("Extraction", phases);
        Assert.Contains("IncludedUpdaterStarted", phases);
        Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, progress.TerminalOutcome);
    }

    [Fact(Explicit = true)]
    public async Task GenerationalLauncher_RolledBack_CleansOuterAndSupervisorEvidence()
    {
        var run = await RunGenerationalLauncherAsync(previousAvailable: true);
        try
        {
            Assert.True(run.Succeeded);
            Assert.Equal("RolledBack", ReadSupervisedOutcome(run.RoleDirectory));
            Assert.Empty(PreparedDirectories(run.StagingRoot));
        }
        finally
        {
            StopExactProcess(Path.Combine(run.Current, "App", "router-balancing.exe"));
        }
    }

    private async Task<GenerationalLauncherRun> RunGenerationalLauncherAsync(bool previousAvailable)
    {
        using var key = new TestSigningKey();
        var previous = await CreatePayloadAsync("1.12.4", ComponentKind.App);
        var candidate = await CreatePayloadAsync("1.14.0", ComponentKind.App);
        var scenario = previousAvailable ? "launcher-rollback" : "launcher-offline";
        var current = Path.Combine(_root, scenario, "install");
        CopyDirectory(previous, current);
        var candidateZip = ZipAndSign(candidate, key);
        var state = Path.Combine(_root, scenario + "-state");
        var runtime = Path.Combine(state, "runtime");
        var roleDirectory = Path.Combine(runtime, "roles");
        Directory.CreateDirectory(roleDirectory);
        var previousZip = ZipAndSign(previous, key);
        await using var server = previousAvailable ? new PreviousReleaseServer(previousZip, key) : null;
        var realSupervisor = Path.Combine(_root, scenario + "-real-supervisor");
        await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
            "RouterBalancing.Updater/RouterBalancing.Updater.csproj", realSupervisor, "Debug");
        var oldData = Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY");
        var oldRuntime = Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY");
        var oldBase = Environment.GetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_BASE_URI");
        var oldCandidateKey = Environment.GetEnvironmentVariable("ROUTER_BALANCING_RELEASE_PUBLIC_KEY");
        var oldPreviousKey = Environment.GetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_PUBLIC_KEY");
        var oldRealSupervisor = Environment.GetEnvironmentVariable("REAL_SUPERVISOR_PATH");
        try
        {
            Environment.SetEnvironmentVariable("REAL_SUPERVISOR_PATH",
                Path.Combine(realSupervisor, "RouterBalancing.Updater.exe"));
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", state);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY", runtime);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_BASE_URI",
                server?.BaseAddress.ToString() ?? "http://127.0.0.1:1/");
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RELEASE_PUBLIC_KEY", key.PublicKeyBase64);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_PUBLIC_KEY", key.PublicKeyBase64);
            Environment.SetEnvironmentVariable("CRASH_PAYLOAD_ROOT", current);
            Environment.SetEnvironmentVariable("CRASH_RELEASE_ID", "1.14.0");
            File.WriteAllText(Path.Combine(runtime, "owner-launch.json"), JsonSerializer.Serialize(new
            {
                ownerExecutablePath = Path.Combine(current, "Owner", "RouterBalancing.SocketOwner.exe"),
                generationDirectory = current,
                packagePath = candidateZip,
                signaturePath = candidateZip + ".sig",
                publicKeyBase64 = key.PublicKeyBase64,
                port = 5280,
                roleDirectory,
                currentPayload = true,
            }));
            var launcher = new GenerationalUpdateLauncher();
            var succeeded = await launcher.PrepareAsync(candidateZip, "1.14.0")
                .WaitAsync(TimeSpan.FromMinutes(3));
            return new GenerationalLauncherRun(succeeded, current, runtime, roleDirectory,
                Path.Combine(roleDirectory, "update-staging"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("REAL_SUPERVISOR_PATH", oldRealSupervisor);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", oldData);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY", oldRuntime);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_BASE_URI", oldBase);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RELEASE_PUBLIC_KEY", oldCandidateKey);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_PUBLIC_KEY", oldPreviousKey);
            Environment.SetEnvironmentVariable("CRASH_PAYLOAD_ROOT", null);
            Environment.SetEnvironmentVariable("CRASH_RELEASE_ID", null);
        }
    }

    private static string ReadSupervisedOutcome(string runtime) => JsonDocument.Parse(
        File.ReadAllText(Path.Combine(runtime, "supervised-update-result.json")))
        .RootElement.GetProperty("state").GetString()!;

    private static string[] PreparedDirectories(string stagingRoot) => Directory.Exists(stagingRoot)
        ? Directory.GetDirectories(stagingRoot, "package-*") : [];

    private sealed record GenerationalLauncherRun(bool Succeeded, string Current, string Runtime,
        string RoleDirectory, string StagingRoot);

    [Theory(Explicit = true)]
    [InlineData(ComponentKind.Owner)]
    [InlineData(ComponentKind.Keeper)]
    public async Task Supervisor_BackendCrash_StopsCandidateProcessesAndStartsHealthyPreviousRuntime(
        ComponentKind changedComponent)
    {
        using var candidateKey = new TestSigningKey();
        using var previousKey = new TestSigningKey();
        var previous = await CreatePayloadAsync("1.13.0", changedComponent);
        await PublishBackendAsync(previous);
        WriteComponentManifest(previous, "1.13.0", changedComponent);
        WriteManifest(previous, "1.13.0");
        var candidate = Path.Combine(_root, "candidate-process-" + changedComponent);
        CopyDirectory(previous, candidate);
        WriteComponentManifest(candidate, "1.14.0", changedComponent);
        WriteManifest(candidate, "1.14.0");
        var current = Path.Combine(_root, "install-process-" + changedComponent);
        CopyDirectory(previous, current);
        var previousZip = ZipAndSign(previous, previousKey);
        var candidateZip = ZipAndSign(candidate, candidateKey);
        await using var server = new PreviousReleaseServer(previousZip, previousKey);
        var candidateState = Path.Combine(_root, "candidate-state-" + changedComponent);
        var previousState = Path.Combine(_root, "previous-state-" + changedComponent);
        var runtime = Path.Combine(previousState, "runtime");
        var supervisor = Path.Combine(_root, "supervisor-process-" + changedComponent);
        await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
            "RouterBalancing.Updater/RouterBalancing.Updater.csproj", supervisor, "Debug");
        var appExecutable = Path.Combine(current, "App", "router-balancing.exe");
        var ownerExecutable = Path.Combine(current, "Owner", "RouterBalancing.SocketOwner.exe");
        var keeperExecutable = Path.Combine(current, "Keeper", "RouterBalancing.Keeper.exe");
        using var candidateApp = Process.Start(new ProcessStartInfo
        {
            FileName = appExecutable,
            WorkingDirectory = Path.GetDirectoryName(appExecutable)!,
            UseShellExecute = false,
            Environment =
            {
                ["ROUTER_BALANCING_DATA_DIRECTORY"] = candidateState,
                ["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = candidateState,
                ["ROUTER_BALANCING_TEST_BACKEND_ROOT"] = current,
            },
        }) ?? throw new InvalidOperationException("Cannot start candidate App.");
        try
        {
            var oldApp = await WaitForHealthyProcessAsync(candidateState);
            var oldOwner = await WaitForHealthyProcessAsync(Path.Combine(candidateState, "Owner"));
            var oldKeeper = await WaitForHealthyProcessAsync(Path.Combine(candidateState, "Keeper"));
            var start = new ProcessStartInfo
            {
                FileName = Path.Combine(supervisor, "RouterBalancing.Updater.exe"),
                WorkingDirectory = supervisor,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = candidateKey.PublicKeyBase64;
            start.Environment["ROUTER_BALANCING_PREVIOUS_PUBLIC_KEY"] = previousKey.PublicKeyBase64;
            start.Environment["ROUTER_BALANCING_PREVIOUS_BASE_URI"] = server.BaseAddress.ToString();
            start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = previousState;
            start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = runtime;
            start.Environment["ROUTER_BALANCING_TEST_BACKEND_ROOT"] = current;
            start.Environment["CRASH_PAYLOAD_ROOT"] = current;
            start.Environment["CRASH_RELEASE_ID"] = "1.14.0";
            start.Environment["CRASH_COMPONENT"] = changedComponent.ToString();
            start.Environment["CRASH_MANIFEST_ONLY"] = "true";
            AddArguments(start, "--supervise", "--zip", candidateZip, "--signature", candidateZip + ".sig",
                "--public-key", candidateKey.PublicKeyBase64, "--release-id", "1.14.0",
                "--staging-root", Path.Combine(_root, "staging-process-" + changedComponent),
                "--generations-root", Path.Combine(_root, "Generations-process-" + changedComponent),
                "--owner-role-directory", runtime, "--current-payload-root", current);

            var exit = await RunAsync(start);
            var outcome = JsonDocument.Parse(File.ReadAllText(Path.Combine(runtime, "supervised-update-result.json")));
            var newApp = await WaitForHealthyProcessAsync(previousState);
            var newOwner = await WaitForHealthyProcessAsync(Path.Combine(previousState, "Owner"));
            var newKeeper = await WaitForHealthyProcessAsync(Path.Combine(previousState, "Keeper"));

            Assert.Equal(0, exit);
            Assert.Equal("RolledBack", outcome.RootElement.GetProperty("state").GetString());
            AssertExited(oldApp);
            AssertExited(oldOwner);
            AssertExited(oldKeeper);
            Assert.NotEqual(oldApp.ProcessId, newApp.ProcessId);
            Assert.NotEqual(oldOwner.ProcessId, newOwner.ProcessId);
            Assert.NotEqual(oldKeeper.ProcessId, newKeeper.ProcessId);
            GenerationPackageInspector.ValidateCurrentPayload(current);
        }
        finally
        {
            StopExactProcess(appExecutable);
            StopExactProcess(ownerExecutable);
            StopExactProcess(keeperExecutable);
        }
    }

    private static async Task PublishBackendAsync(string root)
    {
        await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
            "router balancing test/Fixtures/LegacyHealthApp/LegacyHealthApp.csproj",
            Path.Combine(root, "Owner"), "Debug", "-p:AssemblyName=RouterBalancing.SocketOwner");
        await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
            "router balancing test/Fixtures/LegacyHealthApp/LegacyHealthApp.csproj",
            Path.Combine(root, "Keeper"), "Debug", "-p:AssemblyName=RouterBalancing.Keeper");
        File.Copy(Path.Combine(root, "Owner", "hostfxr.dll"),
            Path.Combine(root, "Keeper", "hostfxr.dll"), overwrite: true);
    }

    private static async Task<ProcessEvidence> WaitForHealthyProcessAsync(string state)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        using var client = new HttpClient();
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var processId = int.Parse(await File.ReadAllTextAsync(Path.Combine(state, "legacy-health.pid")));
                var port = int.Parse(await File.ReadAllTextAsync(Path.Combine(state, "legacy-health.port")));
                using var response = await client.GetAsync($"http://127.0.0.1:{port}/health");
                response.EnsureSuccessStatusCode();
                using var process = Process.GetProcessById(processId);
                if (process.HasExited) throw new InvalidOperationException($"Process {processId} exited after health.");
                return new ProcessEvidence(processId, process.StartTime.ToUniversalTime().Ticks);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or FormatException
                or ArgumentException or InvalidOperationException)
            {
                await Task.Delay(100);
            }
        }
        throw new TimeoutException($"No owned healthy process appeared for {state}.");
    }

    private static void AssertExited(ProcessEvidence expected)
    {
        try
        {
            using var process = Process.GetProcessById(expected.ProcessId);
            if (process.StartTime.ToUniversalTime().Ticks != expected.StartedUtcTicks) return;
            Assert.True(process.HasExited, $"Candidate process {expected.ProcessId} is still running.");
        }
        catch (ArgumentException) { }
    }

    private sealed record ProcessEvidence(int ProcessId, long StartedUtcTicks);

    private async Task<string> CreatePayloadAsync(string releaseId, ComponentKind changedComponent)
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, "payload-" + releaseId)).FullName;
        var app = Path.Combine(root, "App");
        var keeper = Path.Combine(root, "Keeper");
        var owner = Path.Combine(root, "Owner");
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(keeper);
        Directory.CreateDirectory(owner);
        await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
            "router balancing test/Fixtures/LegacyHealthApp/LegacyHealthApp.csproj", app, "Debug");
        await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
            "router balancing test/Fixtures/CrashUpdater/CrashUpdater.csproj", app, "Debug");
        File.WriteAllText(Path.Combine(root, "router-balancing.exe"), "root");
        File.WriteAllText(Path.Combine(root, "router-balancing.runtimeconfig.json"), "root-config");
        File.WriteAllText(Path.Combine(root, "hostfxr.dll"), "host");
        File.WriteAllText(Path.Combine(keeper, "RouterBalancing.Keeper.exe"),
            changedComponent == ComponentKind.Keeper ? releaseId : "keeper");
        File.WriteAllText(Path.Combine(keeper, "hostfxr.dll"), "host");
        File.WriteAllText(Path.Combine(keeper, "RouterBalancing.Keeper.runtimeconfig.json"), "keeper-config");
        File.WriteAllText(Path.Combine(owner, "RouterBalancing.SocketOwner.exe"),
            changedComponent == ComponentKind.Owner ? releaseId : "owner");
        WriteComponentManifest(root, releaseId, changedComponent);
        WriteManifest(root, releaseId);
        return root;
    }

    private static void WriteComponentManifest(string root, string releaseId, ComponentKind changedComponent)
    {
        var manifest = new ComponentUpdateManifest
        {
            ReleaseId = releaseId,
            ProtocolMajor = 1,
            ProtocolMinorMinimum = 0,
            ProtocolMinorMaximum = 0,
        };
        Add(ComponentKind.App, changedComponent == ComponentKind.App);
        Add(ComponentKind.Owner, changedComponent == ComponentKind.Owner);
        Add(ComponentKind.Keeper, changedComponent == ComponentKind.Keeper);
        File.WriteAllText(Path.Combine(root, "component-manifest.json"), JsonSerializer.Serialize(manifest));

        void Add(ComponentKind kind, bool changed)
        {
            var directory = Path.Combine(root, kind.ToString());
            var prefix = kind + "/";
            var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(path => new ComponentFile(prefix + Path.GetRelativePath(directory, path).Replace('\\', '/'),
                    Hash(path))).ToList();
            manifest.Components.Add(new ComponentPayload(kind, changed, changed ? releaseId : "1.12.4", files));
        }
    }

    private static void WriteManifest(string root, string releaseId)
    {
        var manifest = new GenerationBundleManifest
        {
            ReleaseId = releaseId,
            RuntimeIdentifier = "win-x64",
            ProtocolMajor = 1,
            ProtocolMinorMinimum = 0,
            ProtocolMinorMaximum = 0,
            AppEntryPoint = "App/router-balancing.exe",
            KeeperEntryPoint = "Keeper/RouterBalancing.Keeper.exe",
            Files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(path => !path.Equals(Path.Combine(root, "bundle.json"), StringComparison.OrdinalIgnoreCase))
                .Select(path => new GenerationBundleFile(Path.GetRelativePath(root, path).Replace('\\', '/'),
                    Hash(path))).ToArray(),
        };
        File.WriteAllText(Path.Combine(root, "bundle.json"), JsonSerializer.Serialize(manifest,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    private static string ZipAndSign(string root, TestSigningKey key)
    {
        var zip = Path.Combine(Path.GetDirectoryName(root)!, Path.GetFileName(root) + ".zip");
        ZipFile.CreateFromDirectory(root, zip);
        File.WriteAllText(zip + ".sig", key.SignToBase64(File.ReadAllBytes(zip)));
        return zip;
    }

    private static async Task<int> RunAsync(ProcessStartInfo start)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start supervisor.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
        if (process.ExitCode != 0)
        {
            // Previous App có thể giữ inherited handles sau supervisor exit; diagnostics không được treo test.
            try
            {
                Console.WriteLine(await error.WaitAsync(TimeSpan.FromSeconds(10)));
                Console.WriteLine(await output.WaitAsync(TimeSpan.FromSeconds(10)));
            }
            catch (TimeoutException)
            {
                Console.WriteLine("Supervisor diagnostics are still held by a child process.");
            }
        }
        return process.ExitCode;
    }

    private static void StopExactProcess(string executable)
    {
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase)
                    && !process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit(30_000);
                }
            }
            catch { }
            finally { process.Dispose(); }
        }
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

    private static void AddArguments(ProcessStartInfo start, params string[] arguments)
    {
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private sealed class PreviousReleaseServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly TestSigningKey _key;

        public PreviousReleaseServer(string packagePath, TestSigningKey key)
        {
            _key = key;
            BaseAddress = new Uri($"http://127.0.0.1:{FreePort()}/");
            PackagePath = packagePath;
            _listener.Prefixes.Add(BaseAddress.ToString());
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        public Uri BaseAddress { get; }
        private string PackagePath { get; }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (HttpListenerException) { break; }
                var path = context.Request.Url?.AbsolutePath ?? string.Empty;
                var payload = path.EndsWith(".sig", StringComparison.Ordinal)
                    ? System.Text.Encoding.UTF8.GetBytes(_key.SignToBase64(File.ReadAllBytes(PackagePath)))
                    : File.ReadAllBytes(PackagePath);
                await context.Response.OutputStream.WriteAsync(payload);
                context.Response.Close();
            }
        }

        public ValueTask DisposeAsync()
        {
            _listener.Stop();
            _listener.Close();
            return ValueTask.CompletedTask;
        }

        private static int FreePort()
        {
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }

    public void Dispose()
    {
        if (Environment.GetEnvironmentVariable("RB_KEEP_EVIDENCE") == "1")
        {
            Console.WriteLine($"EvidenceRoot={_root}");
            return;
        }
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
