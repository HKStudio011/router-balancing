using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Owner.V1;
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
                RedirectStandardOutput = true,
                RedirectStandardError = true,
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
            using var client = new OwnerControlGrpcClient(await roles.ReadCurrentAsync(OwnerRole.Ui));
            var status = await client.GetStatusAsync();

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
            File.Delete(Path.Combine(derivative, "bundle.json"));
            WriteManifest(derivative, "smoke-b");
            var updateZip = Path.Combine(root.FullName, "smoke-b.zip");
            ZipFile.CreateFromDirectory(derivative, updateZip);
            var updateSignature = updateZip + ".sig";
            File.WriteAllText(updateSignature, key.SignToBase64(File.ReadAllBytes(updateZip)));
            await RunUpdaterAsync(app, derivative, updateZip, updateSignature, key,
                Path.Combine(root.FullName, "Generations"), Path.Combine(data, "runtime"));

            var committed = await WaitForCommitAsync(client, status.GenerationId);
            Assert.Equal("Committed", committed.State);
            Assert.NotEqual(status.GenerationId, committed.DispatchOwnerGenerationId);
            Assert.False(ownerProcess.HasExited);
        }
        finally
        {
            if (ownerProcess is { HasExited: false })
            {
                ownerProcess.Kill(entireProcessTree: true);
                await ownerProcess.WaitForExitAsync();
            }
            ownerProcess?.Dispose();
            root.Delete(recursive: true);
        }
    }

    private static async Task RunUpdaterAsync(string app, string source, string zip, string signature,
        TestSigningKey key, string generationsRoot, string roleDirectory)
    {
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(app, "RouterBalancing.Updater.exe"),
            WorkingDirectory = app,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("--generation");
        start.ArgumentList.Add("--zip");
        start.ArgumentList.Add(zip);
        start.ArgumentList.Add("--signature");
        start.ArgumentList.Add(signature);
        start.ArgumentList.Add("--public-key");
        start.ArgumentList.Add(key.PublicKeyBase64);
        start.ArgumentList.Add("--release-id");
        start.ArgumentList.Add("smoke-b");
        start.ArgumentList.Add("--staging-root");
        start.ArgumentList.Add(Path.Combine(generationsRoot, "staging"));
        start.ArgumentList.Add("--generations-root");
        start.ArgumentList.Add(generationsRoot);
        start.ArgumentList.Add("--owner-role-directory");
        start.ArgumentList.Add(roleDirectory);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start Updater.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Updater failed: {await process.StandardError.ReadToEndAsync()}");
        _ = source;
    }

    private static async Task<HandoffSnapshot> WaitForCommitAsync(OwnerControlGrpcClient client,
        string oldGenerationId)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var snapshot = await client.GetHandoffAsync();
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

    private static bool IsElevated()
    {
        var sid = new byte[64];
        if (!CreateWellKnownSid(26, IntPtr.Zero, sid, out var size)) return true;
        Array.Resize(ref sid, size);
        return CheckTokenMembership(IntPtr.Zero, sid, out var isMember) && isMember;
    }

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateWellKnownSid(int sidType, IntPtr domainSid,
        byte[] sid, out int sidSize);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CheckTokenMembership(IntPtr tokenHandle, byte[] sid,
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] out bool isMember);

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
        start.ArgumentList.Add("Release");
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
        using var client = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}") };
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (owner.HasExited)
                throw new InvalidOperationException("Owner exited early; see captured process output.");
            try
            {
                var response = await client.GetAsync("/health");
                if (response.StatusCode == HttpStatusCode.OK) return;
            }
            catch (HttpRequestException)
            {
                // Owner chưa bind xong.
            }
            await Task.Delay(100);
        }
        throw new TimeoutException("Packaged Owner did not become healthy.");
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
