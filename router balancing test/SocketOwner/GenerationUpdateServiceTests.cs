using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.Handoff;

namespace router_balancing_test.SocketOwner;

public sealed class GenerationUpdateServiceTests
{
    [Fact]
    public async Task FinalizeCombinedLaunch_WhenComponentsMatchButRootDiffers_PersistsLaunchRecord()
    {
        var root = Directory.CreateTempSubdirectory("rb-finalize-combined-").FullName;
        var runtime = Path.Combine(root, "runtime");
        var previousRuntime = Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY");
        var previousData = Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY");
        try
        {
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY", runtime);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", Path.Combine(root, "data"));
            // Bundle install được recompute từ disk install: entry root = root CŨ của install,
            // entry component khớp candidate đã ký — bytes không bao giờ bằng bundle candidate vì
            // root bootstrap thuộc install (P1). Finalize phải so sánh ngữ nghĩa, không so bytes.
            var install = CreatePayload(Path.Combine(root, "install"), "install-root", "keeper");
            var candidate = CreatePayload(Path.Combine(root, "candidate"), "candidate-root", "keeper");
            using var registry = new GenerationClientRegistry();
            using var processes = new GenerationProcessRegistry();
            var updates = new GenerationUpdateService(registry, new GenerationHandoffCoordinator(registry),
                processes, currentPayloadRoot: install);
            var request = Request(root, candidate);

            await updates.FinalizeCombinedLaunchAsync(request);

            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(runtime, "owner-launch.json")));
            Assert.Equal(install, json.RootElement.GetProperty("generationDirectory").GetString());
            Assert.True(json.RootElement.GetProperty("currentPayload").GetBoolean());
        }
        finally
        {
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY", previousRuntime);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", previousData);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task FinalizeCombinedLaunch_WhenCandidateComponentsDiffer_ThrowsWithoutRecord()
    {
        var root = Directory.CreateTempSubdirectory("rb-finalize-differ-").FullName;
        var runtime = Path.Combine(root, "runtime");
        var previousRuntime = Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY");
        var previousData = Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY");
        try
        {
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY", runtime);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", Path.Combine(root, "data"));
            var install = CreatePayload(Path.Combine(root, "install"), "install-root", "keeper");
            var candidate = CreatePayload(Path.Combine(root, "candidate"), "candidate-root", "different-keeper");
            using var registry = new GenerationClientRegistry();
            using var processes = new GenerationProcessRegistry();
            var updates = new GenerationUpdateService(registry, new GenerationHandoffCoordinator(registry),
                processes, currentPayloadRoot: install);
            var request = Request(root, candidate);

            await Assert.ThrowsAsync<InvalidDataException>(() => updates.FinalizeCombinedLaunchAsync(request));

            Assert.False(File.Exists(Path.Combine(runtime, "owner-launch.json")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY", previousRuntime);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", previousData);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static PrepareHandoffRequest Request(string root, string finalDirectory) => new()
    {
        ReleaseId = "1.14.0",
        FinalDirectory = finalDirectory,
        PackagePath = Path.Combine(root, "package.zip"),
        SignaturePath = Path.Combine(root, "package.zip.sig"),
        PublicKeyBase64 = "public-key",
    };

    private static string CreatePayload(string root, string rootExe, string keeperText)
    {
        Directory.CreateDirectory(root);
        foreach (var directory in new[] { "App", "Owner", "Keeper" })
            Directory.CreateDirectory(Path.Combine(root, directory));
        File.WriteAllText(Path.Combine(root, "router-balancing.exe"), rootExe);
        File.WriteAllText(Path.Combine(root, "router-balancing.runtimeconfig.json"), "same");
        File.WriteAllText(Path.Combine(root, "hostfxr.dll"), "same");
        File.WriteAllText(Path.Combine(root, "App", "router-balancing.exe"), "app");
        File.WriteAllText(Path.Combine(root, "App", "hostfxr.dll"), "same");
        File.WriteAllText(Path.Combine(root, "App", "router-balancing.runtimeconfig.json"), "same");
        File.WriteAllText(Path.Combine(root, "Owner", "RouterBalancing.SocketOwner.exe"), "owner");
        File.WriteAllText(Path.Combine(root, "Keeper", "RouterBalancing.Keeper.exe"), keeperText);
        File.WriteAllText(Path.Combine(root, "Keeper", "hostfxr.dll"), "same");
        File.WriteAllText(Path.Combine(root, "Keeper", "RouterBalancing.Keeper.runtimeconfig.json"), "same");
        File.WriteAllText(Path.Combine(root, "component-manifest.json"), "same");
        WriteBundle(root, "1.14.0");
        return root;
    }

    private static void WriteBundle(string root, string releaseId)
    {
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !path.Equals(Path.Combine(root, "bundle.json"), StringComparison.OrdinalIgnoreCase))
            .Select(path => new
            {
                path = Path.GetRelativePath(root, path).Replace('\\', '/'),
                sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(),
            })
            .OrderBy(file => file.path, StringComparer.Ordinal)
            .ToArray();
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

    [Fact]
    public async Task PersistCommittedLaunch_WhenRuntimeDiffersFromData_WritesUnderRuntime()
    {
        var root = Directory.CreateTempSubdirectory("rb-commit-runtime-").FullName;
        var data = Path.Combine(root, "data");
        var runtime = Path.Combine(root, "runtime");
        var previousData = Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY");
        var previousRuntime = Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY");
        try
        {
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", data);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY", runtime);
            using var registry = new GenerationClientRegistry();
            using var processes = new GenerationProcessRegistry();
            var coordinator = new GenerationHandoffCoordinator(registry);
            var updates = new GenerationUpdateService(registry, coordinator, processes);
            var generation = Path.Combine(root, "Generations", "release-a");
            var request = new PrepareHandoffRequest
            {
                ReleaseId = "release-a",
                FinalDirectory = generation,
                PackagePath = Path.Combine(root, "release-a.zip"),
                SignaturePath = Path.Combine(root, "release-a.zip.sig"),
                PublicKeyBase64 = "public-key",
            };

            await (Task)typeof(GenerationUpdateService).GetMethod("PersistCommittedLaunchAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(updates, [request])!;

            var recordPath = Path.Combine(runtime, "owner-launch.json");
            Assert.True(File.Exists(recordPath));
            Assert.False(File.Exists(Path.Combine(data, "owner-launch.json")));
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(recordPath));
            Assert.Equal(Path.Combine(runtime, "runtime"),
                json.RootElement.GetProperty("roleDirectory").GetString());
            Assert.Equal(generation, json.RootElement.GetProperty("generationDirectory").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", previousData);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY", previousRuntime);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
