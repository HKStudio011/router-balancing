using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.SocketOwner.Generations;

namespace router_balancing_test.Update;

/// <summary>Package smoke: một payload self-contained, đủ entry points và không nhúng previous release.</summary>
public sealed class ComponentPackageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-component-package-").FullName;

    [Fact]
    public async Task PublishComponentPackage_CreatesSingleLaunchableLayoutWithVerifiedHashes()
    {
        var app = CreatePayload("app", "router-balancing.exe");
        File.WriteAllText(Path.Combine(app, "RouterBalancing.Updater.exe"), "updater");
        var keeper = CreatePayload("keeper", "RouterBalancing.Keeper.exe");
        var owner = CreatePayload("owner", "RouterBalancing.SocketOwner.exe");
        var bootstrapper = CreatePayload("bootstrapper", "router-balancing.exe");

        var result = await RunPowerShell(["-ReleaseId", "1.14.0", "-OutputRoot", Path.Combine(_root, "output"),
            "-AppSource", app, "-KeeperSource", keeper, "-OwnerSource", owner,
            "-BootstrapperSource", bootstrapper]);

        Assert.True(result.ExitCode == 0, result.Error);
        var package = Path.Combine(_root, "output", "package");
        foreach (var relative in new[]
        {
            "router-balancing.exe", "router-balancing.runtimeconfig.json", "hostfxr.dll",
            "App/router-balancing.exe", "App/RouterBalancing.Updater.exe",
            "Keeper/RouterBalancing.Keeper.exe", "Owner/RouterBalancing.SocketOwner.exe",
            "bundle.json", "component-manifest.json",
        })
        {
            Assert.True(File.Exists(Path.Combine(package, relative)), $"Missing package entry: {relative}");
        }
        Assert.False(Directory.Exists(Path.Combine(package, "Generations")));
        Assert.False(Directory.Exists(Path.Combine(package, "LegacyMigration")));
        Assert.False(Directory.Exists(Path.Combine(package, "LegacyBackup")));
        Assert.Empty(Directory.EnumerateFiles(package, "*.zip", SearchOption.AllDirectories));

        var manifestPath = Path.Combine(package, "component-manifest.json");
        var productionManifest = JsonSerializer.Deserialize<ComponentUpdateManifest>(
            File.ReadAllText(manifestPath), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
            });
        Assert.NotNull(productionManifest);
        Assert.Equal(3, ComponentUpdatePlanner.Build(productionManifest).Actions.Count);

        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        Assert.Equal("1.14.0", manifest.RootElement.GetProperty("releaseId").GetString());
        var components = manifest.RootElement.GetProperty("components").EnumerateArray()
            .ToDictionary(item => item.GetProperty("kind").GetString()!);
        Assert.Equal(["App", "Keeper", "Owner"], components.Keys.Order().ToArray());
        foreach (var component in components.Values)
        {
            Assert.True(component.GetProperty("changed").GetBoolean());
            foreach (var file in component.GetProperty("files").EnumerateArray())
            {
                var relative = file.GetProperty("path").GetString()!;
                var expected = Convert.ToHexString(SHA256.HashData(
                    File.ReadAllBytes(Path.Combine(package, relative)))).ToLowerInvariant();
                Assert.Equal(expected, file.GetProperty("sha256").GetString());
            }
        }
    }

    [Fact]
    public async Task CurrentPayloadInspector_ValidatesExtractedLayoutWithoutOriginalZip()
    {
        var app = CreatePayload("app", "router-balancing.exe");
        File.WriteAllText(Path.Combine(app, "RouterBalancing.Updater.exe"), "updater");
        var keeper = CreatePayload("keeper", "RouterBalancing.Keeper.exe");
        var owner = CreatePayload("owner", "RouterBalancing.SocketOwner.exe");
        var bootstrapper = CreatePayload("bootstrapper", "router-balancing.exe");
        var result = await RunPowerShell(["-ReleaseId", "1.14.0", "-OutputRoot", Path.Combine(_root, "output"),
            "-AppSource", app, "-KeeperSource", keeper, "-OwnerSource", owner,
            "-BootstrapperSource", bootstrapper]);
        Assert.True(result.ExitCode == 0, result.Error);
        var package = Path.Combine(_root, "output", "package");

        var manifest = GenerationPackageInspector.ValidateCurrentPayload(package);

        Assert.Equal("1.14.0", manifest.ReleaseId);
        File.WriteAllText(Path.Combine(package, "Owner", "RouterBalancing.SocketOwner.exe"), "tampered");
        Assert.Throws<InvalidDataException>(() => GenerationPackageInspector.ValidateCurrentPayload(package));
    }

    [Fact]
    public async Task PublishComponentPackage_MissingIncludedUpdater_IsRejected()
    {
        var app = CreatePayload("app", "router-balancing.exe");
        var keeper = CreatePayload("keeper", "RouterBalancing.Keeper.exe");
        var owner = CreatePayload("owner", "RouterBalancing.SocketOwner.exe");
        var bootstrapper = CreatePayload("bootstrapper", "router-balancing.exe");

        var result = await RunPowerShell(["-ReleaseId", "1.14.0", "-OutputRoot", Path.Combine(_root, "output"),
            "-AppSource", app, "-KeeperSource", keeper, "-OwnerSource", owner,
            "-BootstrapperSource", bootstrapper]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("updater", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(_root, "output", "package")));
    }

    [Theory]
    [InlineData("vite-project/package.json", "vite-project")]
    [InlineData("node_modules/example.dll", "node_modules")]
    [InlineData("onnxruntime.dll", "onnxruntime")]
    public async Task PublishComponentPackage_ForbiddenDevelopmentArtifact_IsRejected(
        string relativePath, string expectedErrorFragment)
    {
        var app = CreatePayload("app-forbidden", "router-balancing.exe");
        File.WriteAllText(Path.Combine(app, "RouterBalancing.Updater.exe"), "updater");
        var forbidden = Path.Combine(app, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(forbidden)!);
        File.WriteAllText(forbidden, "forbidden");
        var keeper = CreatePayload("keeper-forbidden", "RouterBalancing.Keeper.exe");
        var owner = CreatePayload("owner-forbidden", "RouterBalancing.SocketOwner.exe");
        var bootstrapper = CreatePayload("bootstrapper-forbidden", "router-balancing.exe");
        var output = Path.Combine(_root, "output-" + relativePath.Replace('/', '_'));

        var result = await RunPowerShell(["-ReleaseId", "1.14.0", "-OutputRoot", output,
            "-AppSource", app, "-KeeperSource", keeper, "-OwnerSource", owner,
            "-BootstrapperSource", bootstrapper]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(expectedErrorFragment, result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(output, "package")));
    }

    private string CreatePayload(string name, string executable)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, executable), name);
        File.WriteAllText(Path.Combine(path, executable.Replace(".exe", ".runtimeconfig.json")), "{}");
        File.WriteAllText(Path.Combine(path, "hostfxr.dll"), "hostfxr");
        if (name.StartsWith("app", StringComparison.OrdinalIgnoreCase))
        {
            var sidecar = Path.Combine(path, "runtimes", "win-x64", "native", "opencode-proxy.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(sidecar)!);
            File.WriteAllText(sidecar, "sidecar");
        }
        return path;
    }

    private static async Task<PowerShellResult> RunPowerShell(IReadOnlyList<string> arguments)
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "scripts", "publish-component-package.ps1"));
        var start = new ProcessStartInfo
        {
            FileName = "pwsh",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(script);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start pwsh.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new PowerShellResult(process.ExitCode, await outputTask, await errorTask);
    }

    private sealed record PowerShellResult(int ExitCode, string Output, string Error);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
