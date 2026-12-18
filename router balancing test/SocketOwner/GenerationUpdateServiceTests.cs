using System.Reflection;
using System.Text.Json;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.Handoff;

namespace router_balancing_test.SocketOwner;

public sealed class GenerationUpdateServiceTests
{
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
