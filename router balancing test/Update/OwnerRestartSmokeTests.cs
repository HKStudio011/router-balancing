using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using RouterBalancing.Contracts.Generations;
using router_balancing.Services;

namespace router_balancing_test.Update;

public sealed class OwnerRestartSmokeTests
{
    [Fact(Explicit = true)]
    public async Task OwnerRestart_CamelCaseLaunchRecord_RestartsOwnerAndReturnsStatus()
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
        WriteManifest(release, "restart-a");
        var zip = Path.Combine(fixture.Root, "restart-a.zip");
        ZipFile.CreateFromDirectory(release, zip);
        var signature = zip + ".sig";
        File.WriteAllText(signature, key.SignToBase64(File.ReadAllBytes(zip)));
        var port = FreePort();
        var ownerExe = Path.Combine(owner, "RouterBalancing.SocketOwner.exe");
        var ownerStart = fixture.CreateProcess(ownerExe);
        ownerStart.WorkingDirectory = owner;
        ownerStart.RedirectStandardOutput = false;
        ownerStart.RedirectStandardError = false;
        ownerStart.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
        AddArguments(ownerStart, "--generation-dir", release, "--package", zip,
            "--signature", signature, "--public-key", key.PublicKeyBase64, "--port", port.ToString());
        using var ownerProcess = Process.Start(ownerStart)
            ?? throw new InvalidOperationException("Cannot start initial Owner.");
        fixture.Track(ownerProcess);
        await WaitForHealthAsync(ownerProcess, port);
        Mark(fixture, "InitialOwnerHealthy");

        var launchSettingsPath = Path.Combine(fixture.Root, "owner-launch.json");
        File.WriteAllText(launchSettingsPath, JsonSerializer.Serialize(new
        {
            ownerExecutablePath = ownerExe,
            generationDirectory = release,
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
        File.WriteAllText(Path.Combine(release, "bundle.json"), JsonSerializer.Serialize(manifest));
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
