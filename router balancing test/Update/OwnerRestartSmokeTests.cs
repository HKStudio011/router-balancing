using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Readiness;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.SocketOwner.ControlPlane;
using RouterBalancing.Updater;
using router_balancing.Services;

namespace router_balancing_test.Update;

public sealed class OwnerRestartSmokeTests
{
    [Theory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerRestart_LaunchRecord_RestartsOwnerAndReturnsStatus(bool currentPayload)
    {
        using var fixture = new LegacyReleasedFixture(deleteOnDispose: false);
        using var key = new TestSigningKey();
        var release = Path.Combine(fixture.InstallRoot, "Generations", "restart-a");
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
        Mark(fixture, "Published");
        File.WriteAllText(Path.Combine(release, "router-balancing.exe"), "root-entry");
        WriteManifest(release, "restart-a");
        var zip = Path.Combine(fixture.Root, "restart-a.zip");
        ZipFile.CreateFromDirectory(release, zip);
        var signature = zip + ".sig";
        File.WriteAllText(signature, key.SignToBase64(File.ReadAllBytes(zip)));
        var port = FreePort();
        var launchRoot = release;
        if (currentPayload)
        {
            launchRoot = Path.Combine(fixture.InstallRoot, "stable-install");
            CopyDirectory(release, launchRoot);
        }
        var ownerExe = Path.Combine(launchRoot, "Owner", "RouterBalancing.SocketOwner.exe");
        var ownerStart = fixture.CreateProcess(ownerExe);
        ownerStart.WorkingDirectory = Path.GetDirectoryName(ownerExe);
        ownerStart.RedirectStandardOutput = false;
        ownerStart.RedirectStandardError = false;
        ownerStart.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
        AddArguments(ownerStart, "--generation-dir", launchRoot, "--package", zip,
            "--signature", signature, "--public-key", key.PublicKeyBase64, "--port", port.ToString());
        if (currentPayload) AddArguments(ownerStart, "--current-payload", "true");
        using var ownerProcess = Process.Start(ownerStart)
            ?? throw new InvalidOperationException("Cannot start initial Owner.");
        fixture.Track(ownerProcess);
        await WaitForHealthAsync(ownerProcess, port);
        Mark(fixture, "InitialOwnerHealthy");

        var launchSettingsPath = Path.Combine(fixture.Root, "owner-launch.json");
        File.WriteAllText(launchSettingsPath, JsonSerializer.Serialize(new
        {
            ownerExecutablePath = ownerExe,
            generationDirectory = launchRoot,
            currentPayload,
            packagePath = zip,
            signaturePath = signature,
            publicKeyBase64 = key.PublicKeyBase64,
            port,
            roleDirectory = Path.Combine(fixture.StateDirectory, "runtime"),
        }));
        Mark(fixture, "BeforeKill");
        ownerProcess.Kill(entireProcessTree: true);
        Mark(fixture, "KillReturned");
        await ownerProcess.WaitForExitAsync();
        Mark(fixture, "OwnerExited");

        var restartSucceeded = false;
        try
        {
            using var restarted = new OwnerControlClientFactory(launchSettingsPath);
            var restartedStatus = await restarted.GetStatusAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal("restart-a", restartedStatus.ReleaseId);
            Assert.True(restartedStatus.DispatchAllowed);
            restartSucceeded = true;
        }
        catch (Exception ex)
        {
            File.AppendAllText(Path.Combine(fixture.StateDirectory, "restart-smoke-progress.log"),
                $"{DateTime.UtcNow:O} RestartError={ex}{Environment.NewLine}");
            throw;
        }
        finally
        {
            Mark(fixture, "RestartCallCompleted");
            if (!restartSucceeded) TrackProcessesUnder(fixture);
        }
        Mark(fixture, "RestartStatusReturned");
        var restartedOwner = Process.GetProcesses().Single(process =>
        {
            try
            {
                return string.Equals(process.MainModule?.FileName, ownerExe, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        });
        fixture.Track(restartedOwner);
        Assert.False(restartedOwner.HasExited);
        Console.WriteLine($"EvidenceRoot={fixture.Root}");
        Mark(fixture, "TestCompleted");
    }

    [Fact(Explicit = true)]
    public async Task OwnerRestart_AttachExistingKeeper_PreservesKeeperPid()
    {
        using var fixture = new LegacyReleasedFixture(deleteOnDispose: false);
        using var key = new TestSigningKey();
        var release = Path.Combine(fixture.InstallRoot, "Generations", "attach-a");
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
        WriteManifest(release, "attach-a");
        var zip = Path.Combine(fixture.Root, "attach-a.zip");
        ZipFile.CreateFromDirectory(release, zip);
        var signature = zip + ".sig";
        File.WriteAllText(signature, key.SignToBase64(File.ReadAllBytes(zip)));
        var port = FreePort();
        var ownerExe = Path.Combine(owner, "RouterBalancing.SocketOwner.exe");
        Process? attached = null;
        Process? keeperProcess = null;
        try
        {
            var initialStart = fixture.CreateProcess(ownerExe);
            initialStart.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
            AddArguments(initialStart, "--generation-dir", release, "--package", zip,
                "--signature", signature, "--public-key", key.PublicKeyBase64, "--port", port.ToString());
            using var initialOwner = Process.Start(initialStart)
                ?? throw new InvalidOperationException("Cannot start initial Owner.");
            fixture.Track(initialOwner);
            await WaitForHealthAsync(initialOwner, port);
            keeperProcess = Process.GetProcesses().Single(process =>
            {
                try
                {
                    return string.Equals(process.MainModule?.FileName,
                        Path.Combine(keeper, "RouterBalancing.Keeper.exe"), StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    return false;
                }
            });
            var keeperPid = keeperProcess.Id;
            var roles = new OwnerRoleBootstrap(Path.Combine(fixture.StateDirectory, "runtime"));
            using var client = new OwnerControlGrpcClient(await roles.ReadCurrentAsync(OwnerRole.Updater));
            var reconnect = await client.PrepareOwnerUpdateAsync();

            initialOwner.Kill();
            await initialOwner.WaitForExitAsync();
            Assert.False(keeperProcess.HasExited);

            var attachStart = fixture.CreateProcess(ownerExe);
            attachStart.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
            attachStart.RedirectStandardInput = true;
            AddArguments(attachStart, "--generation-dir", release, "--package", zip,
                "--signature", signature, "--public-key", key.PublicKeyBase64, "--port", port.ToString(),
                "--attach-keeper", "true");
            attached = Process.Start(attachStart)
                ?? throw new InvalidOperationException("Cannot start attached Owner.");
            fixture.Track(attached);
            await GenerationReconnect.WriteAsync(attached.StandardInput.BaseStream, reconnect);
            attached.StandardInput.Close();
            await WaitForHealthAsync(attached, port);
            using var restartedClient = new OwnerControlGrpcClient(
                await roles.ReadCurrentAsync(OwnerRole.Ui));
            var status = await restartedClient.GetStatusAsync();

            Assert.Equal(reconnect.GenerationId.ToString(), status.GenerationId);
            Assert.True(status.DispatchAllowed);
            Assert.Equal(keeperPid, keeperProcess.Id);
            Assert.False(keeperProcess.HasExited);
        }
        finally
        {
            if (attached is not null)
            {
                if (!attached.HasExited) attached.Kill();
                attached.Dispose();
            }
            if (keeperProcess is not null)
            {
                if (!keeperProcess.HasExited) keeperProcess.Kill();
                keeperProcess.Dispose();
            }
        }
    }

    [Fact(Explicit = true)]
    public async Task OwnerUpdateExecutor_ApplyCandidate_PreservesKeeperPidAndSocket()
    {
        using var fixture = new LegacyReleasedFixture(deleteOnDispose: false);
        using var key = new TestSigningKey();
        var release = Path.Combine(fixture.InstallRoot, "Generations", "owner-update-a");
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
        WriteManifest(release, "owner-update-a");
        var initialZip = Path.Combine(fixture.Root, "initial-owner.zip");
        ZipFile.CreateFromDirectory(release, initialZip);
        File.WriteAllText(initialZip + ".sig", key.SignToBase64(File.ReadAllBytes(initialZip)));
        var candidate = Path.Combine(fixture.InstallRoot, "Generations", "1.14.0");
        CopyDirectory(release, candidate);
        File.WriteAllText(Path.Combine(candidate, "Owner", "update-marker.txt"), "owner-candidate");
        WriteManifest(candidate, "1.14.0");
        WriteComponentManifest(candidate, "1.14.0");
        WriteManifest(candidate, "1.14.0");
        var zip = Path.Combine(fixture.Root, "owner-update-a.zip");
        ZipFile.CreateFromDirectory(candidate, zip);
        var signature = zip + ".sig";
        File.WriteAllText(signature, key.SignToBase64(File.ReadAllBytes(zip)));
        var port = FreePort();
        var ownerExe = Path.Combine(owner, "RouterBalancing.SocketOwner.exe");
        Process? initialOwner = null;
        Process? keeperProcess = null;
        Process? startedOwner = null;
        var ownedProcesses = new List<Process>();
        try
        {
            var initialStart = fixture.CreateProcess(ownerExe);
            initialStart.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
            AddArguments(initialStart, "--generation-dir", release, "--package", initialZip,
                "--signature", initialZip + ".sig", "--public-key", key.PublicKeyBase64, "--port", port.ToString());
            initialOwner = Process.Start(initialStart)
                ?? throw new InvalidOperationException("Cannot start initial Owner.");
            fixture.Track(initialOwner);
            ownedProcesses.Add(initialOwner);
            await WaitForHealthAsync(initialOwner, port);
            keeperProcess = FindSingleProcess(Path.Combine(keeper, "RouterBalancing.Keeper.exe"));
            ownedProcesses.Add(keeperProcess);
            var keeperPid = keeperProcess.Id;
            var roles = new OwnerRoleBootstrap(Path.Combine(fixture.StateDirectory, "runtime"));
            using var client = new OwnerControlGrpcClient(await roles.ReadCurrentAsync(OwnerRole.Updater));
            var ownerIdentity = new ComponentProcessIdentity(initialOwner.Id,
                initialOwner.StartTime.ToUniversalTime().Ticks, ownerExe);
            var executor = new OwnerUpdateExecutor(release, port,
                async (start, reconnect, capture, ct) =>
                {
                    var pid = await ComponentUpdateProcess.StartOwnerAndWaitAsync(start, reconnect, capture, ct);
                    startedOwner = Process.GetProcessById(pid);
                    ownedProcesses.Add(startedOwner);
                    return pid;
                },
                ComponentUpdateProcess.StopAsync,
                ct => client.PrepareOwnerUpdateAsync(ct),
                () => client.ResumeOwnerUpdateAsync(),
                async _ =>
                {
                    var liveOwner = startedOwner ?? initialOwner
                        ?? throw new InvalidOperationException("No Owner process was captured.");
                    using var liveKeeper = FindSingleProcess(Path.Combine(keeper, "RouterBalancing.Keeper.exe"));
                    using var statusClient = new OwnerControlGrpcClient(
                        await roles.ReadCurrentAsync(OwnerRole.Ui));
                    var status = await statusClient.GetStatusAsync();
                    var socket = LegacyProcessReadiness.GetListeningPorts(liveOwner.Id).Contains(port)
                        ? $"127.0.0.1:{port}" : "missing";
                    return new ComponentBackendEvidence(liveOwner.Id, liveKeeper.Id, socket, status.DispatchAllowed);
                },
                dataDirectory: fixture.StateDirectory,
                runtimeDirectory: fixture.StateDirectory);

            var outcome = await executor.ExecuteOwnerOnlyAsync(CreateOwnerManifest(candidate, "1.14.0"),
                candidate, ownerIdentity, CancellationToken.None);

            Assert.True(outcome == ComponentUpdateOutcome.Committed, executor.LastError?.ToString());
            Assert.True(initialOwner.HasExited);
            Assert.NotNull(startedOwner);
            Assert.False(startedOwner.HasExited);
            Assert.Equal(ownerExe, startedOwner.MainModule?.FileName);
            Assert.Contains(port, LegacyProcessReadiness.GetListeningPorts(startedOwner.Id));
            Assert.Equal("owner-candidate", File.ReadAllText(Path.Combine(release, "Owner", "update-marker.txt")));
            Assert.Equal(keeperPid, keeperProcess.Id);
            Assert.False(keeperProcess.HasExited);
            using var restartedClient = new OwnerControlGrpcClient(await roles.ReadCurrentAsync(OwnerRole.Ui));
            Assert.True((await restartedClient.GetStatusAsync()).DispatchAllowed);
        }
        finally
        {
            foreach (var process in ownedProcesses)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                        if (!process.WaitForExit(30_000))
                            throw new TimeoutException($"Tracked test process {process.Id} did not exit.");
                    }
                }
                catch (InvalidOperationException) { }
                finally { process.Dispose(); }
            }
        }
    }

    private static Process FindSingleProcess(string executable)
    {
        return Process.GetProcesses().Single(process =>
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

    private static void CopyDirectory(string source, string destination)
    {
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static void WriteComponentManifest(string root, string releaseId)
    {
        File.WriteAllText(Path.Combine(root, "component-manifest.json"),
            JsonSerializer.Serialize(CreateOwnerManifest(root, releaseId)));
    }

    private static ComponentUpdateManifest CreateOwnerManifest(string root, string releaseId)
    {
        using var bundle = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "bundle.json")));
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
        manifest.Components.Add(new ComponentPayload(ComponentKind.Owner, true, releaseId,
            files.Where(file => file.Path.StartsWith("Owner/", StringComparison.Ordinal)).ToList()));
        manifest.Components.Add(new ComponentPayload(ComponentKind.Keeper, false, "1.13.5",
            files.Where(file => file.Path.StartsWith("Keeper/", StringComparison.Ordinal)).ToList()));
        return manifest;
    }

    private static void TrackProcessesUnder(LegacyReleasedFixture fixture)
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

    private static void Mark(LegacyReleasedFixture fixture, string stage) =>
        File.AppendAllText(Path.Combine(fixture.StateDirectory, "restart-smoke-progress.log"),
            $"{DateTime.UtcNow:O} {stage}{Environment.NewLine}");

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
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Publish failed: {project}\n{await process.StandardError.ReadToEndAsync()}");
    }

    private static void WriteManifest(string release, string releaseId)
    {
        var files = Directory.EnumerateFiles(release, "*", SearchOption.AllDirectories)
            .Where(path => !path.Equals(Path.Combine(release, "bundle.json"), StringComparison.OrdinalIgnoreCase))
            .Select(path => new GenerationBundleFile(Path.GetRelativePath(release, path).Replace('\\', '/'),
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant()))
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
        File.WriteAllText(Path.Combine(release, "bundle.json"), JsonSerializer.Serialize(manifest,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    private static async Task WaitForHealthAsync(Process owner, int port)
    {
        using var client = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}") };
        for (var attempt = 0; attempt < 300; attempt++)
        {
            if (owner.HasExited) throw new InvalidOperationException("Owner exited before health.");
            try
            {
                if ((await client.GetAsync("/health")).StatusCode == HttpStatusCode.OK) return;
            }
            catch (HttpRequestException) { }
            await Task.Delay(100);
        }
        throw new TimeoutException("Owner did not become healthy.");
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void AddArguments(ProcessStartInfo start, params string[] arguments)
    {
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
    }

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
}
