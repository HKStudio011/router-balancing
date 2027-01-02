using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.Core.Update;
using RouterBalancing.SocketOwner.ControlPlane;

namespace router_balancing_test.Update;

/// <summary>Smoke các executable thật, chạy riêng bằng `--explicit only`.</summary>
public sealed class PackagedOwnerSmokeTests
{
    [Fact(Explicit = true)]
    public async Task PackagedOwner_UpdatesToNewGenerationAndUiDetachKeepsOwnerAlive()
    {
        if (IsElevated())
            Assert.Skip("Packaged updater smoke requires an unelevated process.");
        await SelfUpdateCore();
    }

    [Fact(Explicit = true)]
    public async Task Supervisor_SelfUpdate_UsesIncludedUpdatersAcrossThreeReleases() => await SelfUpdateCore();

    private static async Task SelfUpdateCore()
    {
        var root = Directory.CreateTempSubdirectory("rb-packaged-owner-");
        var ownerProcess = default(Process);
        try
        {
            var release = Path.Combine(root.FullName, "Generations", "smoke-a");
            var app = Path.Combine(release, "App");
            var keeper = Path.Combine(release, "Keeper");
            var owner = Path.Combine(release, "Owner");
            Directory.CreateDirectory(app);
            Directory.CreateDirectory(keeper);
            Directory.CreateDirectory(owner);
            await Publish("src/RouterBalancing.Keeper/RouterBalancing.Keeper.csproj", keeper);
            await Publish("src/RouterBalancing.SocketOwner/RouterBalancing.SocketOwner.csproj", owner);
            await Publish("router-balancing/router-balancing.csproj", app,
                "-f", "net10.0-windows10.0.19041.0", "-p:UseMonoRuntime=false");
            File.WriteAllText(Path.Combine(release, "router-balancing.exe"), "root");
            File.WriteAllText(Path.Combine(release, "router-balancing.runtimeconfig.json"), "same");
            File.WriteAllText(Path.Combine(release, "hostfxr.dll"), "same");
            WriteComponentManifest(release, "smoke-a", allChanged: false);
            WriteManifest(release, "smoke-a");
            var zip = Path.Combine(root.FullName, "smoke-a.zip");
            ZipFile.CreateFromDirectory(release, zip);
            using var key = new TestSigningKey();
            var signature = zip + ".sig";
            File.WriteAllText(signature, key.SignToBase64(File.ReadAllBytes(zip)));
            var port = FreePort();
            var data = Path.Combine(root.FullName, "data");
            var ownerExe = Path.Combine(owner, "RouterBalancing.SocketOwner.exe");
            ownerProcess = Process.Start(new ProcessStartInfo
            {
                FileName = ownerExe,
                UseShellExecute = false,
                WorkingDirectory = owner,
                Arguments = OwnerArgs(release, zip, signature, key, port),
                Environment =
                {
                    ["ROUTER_BALANCING_DATA_DIRECTORY"] = data,
                    ["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64,
                },
            }) ?? throw new InvalidOperationException("Cannot start packaged Owner.");
            await WaitForHealthAsync(ownerProcess, port);
            var roles = new OwnerRoleBootstrap(Path.Combine(data, "runtime"));
            RouterBalancing.Contracts.Keeper.V1.GenerationStatus status;
            using (var client = new OwnerControlGrpcClient(await roles.ReadCurrentAsync(OwnerRole.Ui)))
            {
                status = await client.GetStatusAsync();
            }

            Assert.True(status.DispatchAllowed);
            Assert.False(ownerProcess.HasExited);

            var launchSettingsPath = Path.Combine(root.FullName, "owner-launch.json");
            File.WriteAllText(launchSettingsPath, JsonSerializer.Serialize(
                new router_balancing.Services.OwnerControlClientFactory.OwnerLaunchSettings(
                    Path.Combine(owner, "RouterBalancing.SocketOwner.exe"), release, zip, signature,
                    key.PublicKeyBase64, port, Path.Combine(data, "runtime"))));
            using (var maui = new router_balancing.Services.OwnerControlClientFactory(launchSettingsPath))
            {
                var mauiStatus = await maui.GetStatusAsync();
                Assert.True(mauiStatus.DispatchAllowed);
            }
            Assert.False(ownerProcess.HasExited);

            var derivative = Path.Combine(root.FullName, "package-source", "smoke-b");
            CopyDirectory(release, derivative);
            await Publish("RouterBalancing.Updater/RouterBalancing.Updater.csproj",
                Path.Combine(derivative, "App"), "-p:Version=1.0.1");
            File.Delete(Path.Combine(derivative, "bundle.json"));
            WriteComponentManifest(derivative, "smoke-b", allChanged: true);
            WriteManifest(derivative, "smoke-b");
            var updateZip = Path.Combine(root.FullName, "smoke-b.zip");
            ZipFile.CreateFromDirectory(derivative, updateZip);
            var updateSignature = updateZip + ".sig";
            File.WriteAllText(updateSignature, key.SignToBase64(File.ReadAllBytes(updateZip)));
            var updaterAHash = HashFile(Path.Combine(app, "RouterBalancing.Updater.exe"));
            var updaterBHash = HashFile(Path.Combine(derivative, "App", "RouterBalancing.Updater.exe"));
            await RunUpdaterAsync("smoke-b", updateZip, updateSignature, key,
                Path.Combine(root.FullName, "Generations"), Path.Combine(data, "runtime"), release, port);

            using var clientB = new OwnerControlGrpcClient(await roles.ReadCurrentAsync(OwnerRole.Ui));
            var committed = await WaitForCommitAsync(clientB, status.GenerationId);
            Assert.Equal("Committed", committed.State);
            Assert.NotEqual(status.GenerationId, committed.DispatchOwnerGenerationId);
            Assert.True(ownerProcess.HasExited);

            var derivativeC = Path.Combine(root.FullName, "package-source", "smoke-c");
            CopyDirectory(derivative, derivativeC);
            await Publish("RouterBalancing.Updater/RouterBalancing.Updater.csproj",
                Path.Combine(derivativeC, "App"), "-p:Version=1.0.2");
            File.Delete(Path.Combine(derivativeC, "bundle.json"));
            WriteComponentManifest(derivativeC, "smoke-c", allChanged: true);
            WriteManifest(derivativeC, "smoke-c");
            var updateCZip = Path.Combine(root.FullName, "smoke-c.zip");
            ZipFile.CreateFromDirectory(derivativeC, updateCZip);
            var updateCSignature = updateCZip + ".sig";
            File.WriteAllText(updateCSignature, key.SignToBase64(File.ReadAllBytes(updateCZip)));
            var updaterCHash = HashFile(Path.Combine(derivativeC, "App", "RouterBalancing.Updater.exe"));
            Assert.NotEqual(updaterAHash, updaterBHash);
            Assert.NotEqual(updaterBHash, updaterCHash);
            await RunUpdaterAsync("smoke-c", updateCZip, updateCSignature, key,
                Path.Combine(root.FullName, "Generations"), Path.Combine(data, "runtime"), release, port);

            using var clientC = new OwnerControlGrpcClient(await roles.ReadCurrentAsync(OwnerRole.Ui));
            var committedC = await WaitForCommitAsync(clientC, committed.DispatchOwnerGenerationId);
            Assert.Equal("Committed", committedC.State);
            Assert.NotEqual(committed.DispatchOwnerGenerationId, committedC.DispatchOwnerGenerationId);
            Assert.True(ownerProcess.HasExited);
        }
        finally
        {
            StopProcessesUnder(root.FullName);
            if (ownerProcess is { HasExited: false })
            {
                ownerProcess.Kill(entireProcessTree: true);
                await ownerProcess.WaitForExitAsync();
            }
            ownerProcess?.Dispose();
            if (Environment.GetEnvironmentVariable("RB_KEEP_EVIDENCE") != "1")
                await StopAndDeleteWithRetryAsync(root.FullName);
            else Console.WriteLine($"EvidenceRoot={root.FullName}");
        }
    }

    private static Process? FindProcess(string executable)
    {
        var matches = new List<Process>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
                    matches.Add(process);
                else process.Dispose();
            }
            catch { process.Dispose(); }
        }
        if (matches.Count > 1)
        {
            foreach (var process in matches) process.Dispose();
            throw new InvalidOperationException($"Multiple processes match {executable}.");
        }
        return matches.FirstOrDefault();
    }

    private static void StopProcessesUnder(string root)
    {
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (path?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true && !process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit(30_000);
                }
            }
            catch { }
            finally { process.Dispose(); }
        }
    }

    private static async Task StopAndDeleteWithRetryAsync(string root)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            StopProcessesUnder(root);
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(250);
            }
        }
        throw new InvalidOperationException("Could not clean packaged smoke processes/files.");
    }

    private static async Task RunUpdaterAsync(string releaseId, string zip, string signature,
        TestSigningKey key, string generationsRoot, string roleDirectory, string currentPayloadRoot, int publicPort)
    {
        var prepared = PackageUpdateSupervisor.Prepare(zip, signature, releaseId,
            Path.Combine(generationsRoot, "staging"), key.PublicKeyBase64);
        var start = new ProcessStartInfo
        {
            FileName = prepared.ExecutablePath,
            WorkingDirectory = prepared.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("--supervise");
        start.ArgumentList.Add("--zip");
        start.ArgumentList.Add(zip);
        start.ArgumentList.Add("--signature");
        start.ArgumentList.Add(signature);
        start.ArgumentList.Add("--public-key");
        start.ArgumentList.Add(key.PublicKeyBase64);
        start.ArgumentList.Add("--release-id");
        start.ArgumentList.Add(releaseId);
        start.ArgumentList.Add("--staging-root");
        start.ArgumentList.Add(Path.Combine(generationsRoot, "staging"));
        start.ArgumentList.Add("--generations-root");
        start.ArgumentList.Add(generationsRoot);
        start.ArgumentList.Add("--owner-role-directory");
        start.ArgumentList.Add(roleDirectory);
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = Path.GetDirectoryName(roleDirectory)!;
        start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = Path.GetDirectoryName(roleDirectory)!;
        start.ArgumentList.Add("--current-payload-root");
        start.ArgumentList.Add(currentPayloadRoot);
        start.ArgumentList.Add("--public-port");
        start.ArgumentList.Add(publicPort.ToString());
        start.ArgumentList.Add("--data-directory");
        start.ArgumentList.Add(Path.GetDirectoryName(roleDirectory)!);
        start.ArgumentList.Add("--runtime-directory");
        start.ArgumentList.Add(Path.GetDirectoryName(roleDirectory)!);
        start.ArgumentList.Add("--lan-access");
        start.ArgumentList.Add("false");
        using var currentApp = FindProcess(Path.Combine(currentPayloadRoot, "App", "router-balancing.exe"));
        if (currentApp is not null)
        {
            start.ArgumentList.Add("--old-app-pid");
            start.ArgumentList.Add(currentApp.Id.ToString());
            start.ArgumentList.Add("--old-app-started-utc-ticks");
            start.ArgumentList.Add(currentApp.StartTime.ToUniversalTime().Ticks.ToString());
        }
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start Updater.");
        // Tiêu thụ stdout/stderr trong lúc chạy: supervisor ghi diagnostics ra stderr và pipe
        // buffer (~4KB) đầy mà không ai đọc sẽ làm chính supervisor treo theo.
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, args) => { if (args.Data is not null) stdout.AppendLine(args.Data); };
        process.ErrorDataReceived += (_, args) => { if (args.Data is not null) stderr.AppendLine(args.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        // Supervisor không còn overall deadline (drain hợp lệ chờ vô hạn; giới hạn duy nhất là
        // 30 poll lỗi liên tiếp của WaitForCommitAsync) — quá 10 phút là test đang treo,
        // không phải đang chờ; fail sớm để không đóng băng gate.
        // Poll HasExited thay vì WaitForExitAsync: khi đã attach async readers, WaitForExitAsync
        // chờ cả EOF stream — owner/keeper (descendants của updater, kế thừa write handle) giữ
        // EOF không bao giờ đến dù supervisor đã exit (ngữ nghĩa .NET 10, đã chứng minh bằng
        // repro 4-mode; chính EOF-wait này làm 2 lần rerun gate miss cap 10 phút trong vô ích).
        var waitDeadline = Stopwatch.StartNew();
        while (!process.HasExited)
        {
            if (waitDeadline.Elapsed > TimeSpan.FromMinutes(10))
            {
                // Kill kèm toàn bộ diagnostics đã capture — không để mất vị trí treo lần sau.
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                throw new InvalidOperationException(
                    $"Supervisor did not exit within 10 minutes (killed).{stderr}STDOUT{stdout}{DiagnosticsContext(roleDirectory)}");
            }
            await Task.Delay(50);
        }
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Updater failed: {stderr}STDOUT\n{stdout}{DiagnosticsContext(roleDirectory)}");
        }
    }

    private static string DiagnosticsContext(string roleDirectory)
    {
        var outcomePath = Path.Combine(roleDirectory, "supervised-update-result.json");
        var outcome = File.Exists(outcomePath) ? File.ReadAllText(outcomePath) : "missing-outcome";
        var journalPath = Path.Combine(Path.GetDirectoryName(roleDirectory)!, "handoff-journal.json");
        var journal = File.Exists(journalPath) ? File.ReadAllText(journalPath) : "missing-journal";
        return $"\nOutcome={outcome}\nJournal={journal}";
    }

    private static async Task<HandoffSnapshot> WaitForCommitAsync(OwnerControlGrpcClient client,
        string oldGenerationId)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            // Call gRPC không deadline có thể treo vĩnh viễn khi control pipe của owner không
            // còn respond sau rollback — giới hạn mỗi poll 10s để test fail nhanh thay vì đóng băng gate.
            var snapshot = await client.GetHandoffAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (snapshot.State == "Committed")
            {
                Assert.NotEqual(oldGenerationId, snapshot.DispatchOwnerGenerationId);
                return snapshot;
            }
            if (snapshot.State is "RecoveryRequired" or "Faulted" or "Aborted")
                throw new InvalidOperationException($"Handoff failed: {snapshot.State} {snapshot.FailureReason}");
            await Task.Delay(100);
        }
        throw new TimeoutException("Packaged handoff did not commit.");
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)), overwrite: true);
    }

    private static bool IsElevated() => LegacyReleasedUpdateAcceptanceTests.IsElevated();

    private static string RepositoryRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "router-balancing.slnx")))
                directory = directory.Parent;
            return directory?.FullName ?? throw new InvalidOperationException("Cannot locate repository root.");
        }
    }

    private static string OwnerArgs(string release, string zip, string signature, TestSigningKey key, int port) =>
        $"--generation-dir \"{release}\" --package \"{zip}\" --signature \"{signature}\" --public-key \"{key.PublicKeyBase64}\" --port {port}";

    private static async Task Publish(string project, string output, params string[] extraArguments)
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
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("Debug");
        start.ArgumentList.Add("-r");
        start.ArgumentList.Add("win-x64");
        start.ArgumentList.Add("--self-contained");
        start.ArgumentList.Add("true");
        start.ArgumentList.Add("-o");
        start.ArgumentList.Add(output);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start dotnet publish.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"Publish failed: {project}\nExitCode={process.ExitCode}\nSTDOUT\n{await stdout}\nSTDERR\n{await stderr}");
    }

    private static void WriteComponentManifest(string root, string releaseId, bool allChanged)
    {
        var manifest = new ComponentUpdateManifest
        {
            ReleaseId = releaseId,
            ProtocolMajor = 1,
            ProtocolMinorMinimum = 0,
            ProtocolMinorMaximum = 0,
        };
        Add(ComponentKind.App);
        Add(ComponentKind.Owner);
        Add(ComponentKind.Keeper);
        File.WriteAllText(Path.Combine(root, "component-manifest.json"), JsonSerializer.Serialize(manifest));

        void Add(ComponentKind kind)
        {
            var directory = Path.Combine(root, kind.ToString());
            var prefix = kind + "/";
            var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(path => new ComponentFile(prefix + Path.GetRelativePath(directory, path).Replace('\\', '/'),
                    HashFile(path))).ToList();
            manifest.Components.Add(new ComponentPayload(kind, allChanged, releaseId, files));
        }
    }

    private static string HashFile(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static void WriteManifest(string release, string releaseId)
    {
        var files = Directory.EnumerateFiles(release, "*", SearchOption.AllDirectories)
            .Select(path => new GenerationBundleFile(Path.GetRelativePath(release, path).Replace('\\', '/'),
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant()))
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

    private static async Task WaitForHealthAsync(Process owner, int port)
    {
        using var client = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(30),
        };
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(300);
        while (DateTime.UtcNow < deadline)
        {
            if (owner.HasExited)
                throw new InvalidOperationException("Owner exited early; see captured process output.");
            try
            {
                var response = await client.GetAsync("/health");
                if (response.StatusCode == HttpStatusCode.OK) return;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // Owner chưa bind xong; Keeper migration và package validation có thể mất vài chục giây.
            }
            await Task.Delay(1000);
        }
        throw new TimeoutException("Packaged Owner did not become healthy within 300 seconds.");
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
