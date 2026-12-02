using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using RouterBalancing.Core.Update;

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
            var start = fixture.CreateProcess(legacyUpdater);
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
            Assert.True(committed.State == "Committed", failureDetails);
            Assert.Equal("1.13.2-legacy", committed.ReleaseId);
            Assert.True(committed.AppProcessId > 0);
            TrackRootProcesses(fixture);
            await WaitForHealthAsync(port);
            var generation = Path.Combine(fixture.InstallRoot, "Generations", "1.13.2-legacy");
            Assert.True(File.Exists(Path.Combine(generation, "App", "router-balancing.exe")));
            Assert.True(File.Exists(Path.Combine(generation, "Keeper", "RouterBalancing.Keeper.exe")));
            Assert.True(File.Exists(Path.Combine(generation, "Owner", "RouterBalancing.SocketOwner.exe")));

            await StopProcessAsync(committed.AppProcessId!.Value);
            await WaitForHealthAsync(port);
            var ownerCount = CountProcessesUnder(Path.Combine(generation, "Owner"));
            var stableStart = fixture.CreateProcess(Path.Combine(fixture.InstallRoot, "router-balancing.exe"));
            stableStart.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64;
            stableStart.Environment["ROUTER_BALANCING_LEGACY_MIGRATION_PORT"] = port.ToString();
            using var stable = Process.Start(stableStart)
                ?? throw new InvalidOperationException("Cannot start stable bootstrapper.");
            fixture.Track(stable);
            await stable.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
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
        }
    }

    private static async Task<BridgeArtifact> BuildBridgeAsync(LegacyReleasedFixture fixture, TestSigningKey key)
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
        AddArguments(start, "-ReleaseId", "1.13.2", "-PackageId", "v1.13.2", "-OutputRoot", output,
            "-AppSource", app, "-KeeperSource", keeper, "-OwnerSource", owner,
            "-BootstrapperSource", bootstrapper, "-LegacyBackupSource", legacy);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start bridge publisher.");
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Bridge publish failed: {await process.StandardError.ReadToEndAsync()}");
        var outer = Path.Combine(output, "outer", "Generations", "1.13.2");
        var zip = Path.Combine(build, "router-balancing-v1.13.2-win.zip");
        ZipFile.CreateFromDirectory(outer, zip);
        var signature = zip + ".sig";
        File.WriteAllText(signature, key.SignToBase64(File.ReadAllBytes(zip)));
        Assert.True(PackageSignatureVerifier.Verify(zip, signature, key.PublicKeyBase64));
        return new BridgeArtifact(zip, legacy);
    }

    private static async Task<string> EnsureReleasedV1124Async()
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

    private static async Task<Outcome> WaitOutcomeAsync(string stateDirectory)
    {
        var path = Path.Combine(stateDirectory, "legacy-bootstrap-result.json");
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(3);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
                var root = document.RootElement;
                var state = root.GetProperty("state").GetString();
                if (state is "Committed" or "RolledBack" or "RecoveryRequired")
                {
                    return new Outcome(state, root.TryGetProperty("releaseId", out var release)
                        ? release.GetString() : null,
                        root.TryGetProperty("appProcessId", out var appPid) && appPid.ValueKind == JsonValueKind.Number
                            ? appPid.GetInt32() : null,
                        root.TryGetProperty("legacyProcessId", out var legacyPid) && legacyPid.ValueKind == JsonValueKind.Number
                            ? legacyPid.GetInt32() : null,
                        root.TryGetProperty("error", out var error) ? error.GetString() : null);
                }
            }
            await Task.Delay(200);
        }
        var diagnostics = new List<string>();
        foreach (var file in Directory.EnumerateFiles(stateDirectory, "*", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith("migration.json", StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add($"FILE {file}\n{await File.ReadAllTextAsync(file)}");
            }
        }
        throw new TimeoutException("Migration outcome was not persisted within three minutes.\n"
            + string.Join("\n", diagnostics));
    }

    private static async Task PublishAsync(string project, string output, string configuration,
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
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Publish failed {project}: {await process.StandardError.ReadToEndAsync()}");
    }

    private static async Task WaitForHealthAsync(int port)
    {
        using var client = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}") };
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if ((await client.GetAsync("/health")).StatusCode == HttpStatusCode.OK) return;
            }
            catch (HttpRequestException) { }
            await Task.Delay(100);
        }
        throw new TimeoutException("Migrated Owner did not become healthy.");
    }

    private static async Task StopProcessAsync(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
        catch (ArgumentException) { }
    }

    private static void TrackRootProcesses(LegacyReleasedFixture fixture)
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

    private static int CountProcessesUnder(string root)
    {
        return Process.GetProcesses().Count(process =>
        {
            try { return process.MainModule?.FileName?.StartsWith(root, StringComparison.OrdinalIgnoreCase) == true; }
            catch { return false; }
        });
    }

    private static void CopyDirectory(string source, string destination)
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

    private static void AddArguments(ProcessStartInfo start, params string[] arguments)
    {
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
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

    private static bool IsElevated()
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
    private struct TokenElevation
    {
        public int TokenIsElevated;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        ref TokenElevation tokenInformation, int tokenInformationLength, out int returnLength);

    private sealed record BridgeArtifact(string OuterZip, string LegacyBinaries);
    private sealed record Outcome(string? State, string? ReleaseId, int? AppProcessId, int? LegacyProcessId, string? Error);
}
