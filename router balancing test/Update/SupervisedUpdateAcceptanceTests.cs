using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.SocketOwner.Generations;

namespace router_balancing_test.Update;

public sealed class SupervisedUpdateAcceptanceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-supervised-acceptance-").FullName;

    [Fact(Explicit = true)]
    public async Task Supervisor_IncludedAppUpdaterCrash_RestoresPreviousAppAndOwnedHealth()
    {
        using var key = new TestSigningKey();
        var previous = await CreatePayloadAsync("1.12.4", crashUpdater: false);
        var candidate = await CreatePayloadAsync("1.14.0", crashUpdater: true);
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

    private async Task<string> CreatePayloadAsync(string releaseId, bool crashUpdater)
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
        if (crashUpdater)
        {
            await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
                "router balancing test/Fixtures/CrashUpdater/CrashUpdater.csproj", app, "Debug");
        }
        File.WriteAllText(Path.Combine(root, "router-balancing.exe"), "root");
        File.WriteAllText(Path.Combine(root, "router-balancing.runtimeconfig.json"), "root-config");
        File.WriteAllText(Path.Combine(root, "hostfxr.dll"), "host");
        File.WriteAllText(Path.Combine(keeper, "RouterBalancing.Keeper.exe"), "keeper");
        File.WriteAllText(Path.Combine(keeper, "hostfxr.dll"), "host");
        File.WriteAllText(Path.Combine(keeper, "RouterBalancing.Keeper.runtimeconfig.json"), "keeper-config");
        File.WriteAllText(Path.Combine(owner, "RouterBalancing.SocketOwner.exe"), "owner");
        WriteComponentManifest(root, releaseId, crashUpdater);
        WriteManifest(root, releaseId);
        return root;
    }

    private static void WriteComponentManifest(string root, string releaseId, bool appChanged)
    {
        var manifest = new ComponentUpdateManifest
        {
            ReleaseId = releaseId,
            ProtocolMajor = 1,
            ProtocolMinorMinimum = 0,
            ProtocolMinorMaximum = 0,
        };
        Add(ComponentKind.App, appChanged);
        Add(ComponentKind.Owner, false);
        Add(ComponentKind.Keeper, false);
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
            throw new InvalidOperationException($"Supervisor failed: {await error}\n{await output}");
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
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
