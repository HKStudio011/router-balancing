using System.Diagnostics;
using System.Net;
using System.Text.Json;
using RouterBalancing.LegacyMigrationBootstrap;
using RouterBalancing.SocketOwner.Generations;

namespace router_balancing_test.Update;

public sealed class LegacyMigrationCleanupAcceptanceTests
{
    [Fact(Explicit = true)]
    public async Task Cleanup_RealProcesses_StartsRootAndSecondBootstrapDoesNotMigrate()
    {
        using var fixture = new LegacyReleasedFixture();
        var install = fixture.InstallRoot;
        var state = fixture.StateDirectory;
        var generation = Path.Combine(install, "Generations", "1.13.5-legacy");
        var oldData = Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY");
        var oldRuntime = Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY");
        var oldBackend = Environment.GetEnvironmentVariable("ROUTER_BALANCING_TEST_BACKEND_ROOT");
        try
        {
            await PublishPayloadAsync(install);
            Directory.CreateDirectory(Path.Combine(install, "LegacyMigration"));
            Directory.CreateDirectory(Path.Combine(install, "LegacyBackup"));
            File.WriteAllText(Path.Combine(install, "LegacyMigration", "metadata.json"), "guard");
            File.WriteAllText(Path.Combine(install, "LegacyBackup", "guard.txt"), "guard");
            File.WriteAllText(Path.Combine(install, "LegacyRecovery.ps1"), "guard");
            File.WriteAllText(Path.Combine(install, "LegacyRecovery.cmd"), "guard");
            LegacyReleasedUpdateAcceptanceTests.WriteManifest(install, "1.13.5");
            CopyDirectory(Path.Combine(install, "App"), Path.Combine(generation, "App"));
            CopyDirectory(Path.Combine(install, "Owner"), Path.Combine(generation, "Owner"));
            CopyDirectory(Path.Combine(install, "Keeper"), Path.Combine(generation, "Keeper"));
            Directory.CreateDirectory(Path.Combine(install, "Generations", "staging"));
            File.WriteAllText(Path.Combine(install, "legacy-migration.json"), "journal");
            File.WriteAllText(Path.Combine(install, "router-balancing-launcher.cmd"), "journal");
            File.WriteAllText(Path.Combine(install, "start-current-generation.ps1"), "journal");
            File.WriteAllText(Path.Combine(state, "owner-launch.json"), "nested-launch");
            Directory.CreateDirectory(Path.Combine(state, "runtime"));
            File.WriteAllText(Path.Combine(state, "runtime", "owner-epoch"), Guid.NewGuid().ToString());
            File.WriteAllText(Path.Combine(state, "router-balancing.db"), "user-database");
            var nestedStart = fixture.CreateProcess(Path.Combine(generation, "App", "router-balancing.exe"));
            nestedStart.Environment["ROUTER_BALANCING_TEST_BACKEND_ROOT"] = generation;
            using var nested = Process.Start(nestedStart)
                ?? throw new InvalidOperationException("Cannot start nested App.");
            fixture.Track(nested);
            var oldApp = await WaitForHealthyProcessAsync(state);
            var oldOwner = await WaitForHealthyProcessAsync(Path.Combine(state, "Owner"));
            var oldKeeper = await WaitForHealthyProcessAsync(Path.Combine(state, "Keeper"));
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", state);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY", state);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_TEST_BACKEND_ROOT", install);
            var cleanup = new LegacyMigrationCleanup(install, state, new SystemMigrationProcessRunner());

            var result = await cleanup.CompleteAsync("1.13.5-legacy", CancellationToken.None);
            cleanup.MarkReadyToDelete();
            await cleanup.CommitAsync();

            var newApp = await WaitForHealthyProcessAsync(state);
            var newOwner = await WaitForHealthyProcessAsync(Path.Combine(state, "Owner"));
            var newKeeper = await WaitForHealthyProcessAsync(Path.Combine(state, "Keeper"));
            Assert.Equal(result.AppProcessId, newApp.ProcessId);
            AssertExited(oldApp);
            AssertExited(oldOwner);
            AssertExited(oldKeeper);
            Assert.NotEqual(oldApp.ProcessId, newApp.ProcessId);
            Assert.NotEqual(oldOwner.ProcessId, newOwner.ProcessId);
            Assert.NotEqual(oldKeeper.ProcessId, newKeeper.ProcessId);
            Assert.False(Directory.Exists(Path.Combine(install, "Generations")));
            Assert.False(Directory.Exists(Path.Combine(install, "LegacyMigration")));
            Assert.False(Directory.Exists(Path.Combine(install, "LegacyBackup")));
            Assert.False(File.Exists(Path.Combine(state, "owner-launch.json")));
            Assert.False(File.Exists(Path.Combine(state, "runtime", "owner-epoch")));
            Assert.Equal("user-database", File.ReadAllText(Path.Combine(state, "router-balancing.db")));
            GenerationPackageInspector.ValidateCurrentPayload(install);

            await LegacyMigrationCleanup.StopProcessesAsync(install);
            var secondStart = fixture.CreateProcess(Path.Combine(install, "router-balancing.exe"));
            using var second = Process.Start(secondStart)
                ?? throw new InvalidOperationException("Cannot start root bootstrapper again.");
            fixture.Track(second);
            await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal(0, second.ExitCode);
            using var outcome = JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(state, "legacy-bootstrap-result.json")));
            Assert.Equal("Committed", outcome.RootElement.GetProperty("state").GetString());
            Assert.Equal("1.13.5", outcome.RootElement.GetProperty("releaseId").GetString());
            Assert.Equal(install, outcome.RootElement.GetProperty("generationDirectory").GetString());
            Assert.True(outcome.RootElement.GetProperty("appProcessId").GetInt32() > 0);
            Assert.Equal("user-database", File.ReadAllText(Path.Combine(state, "router-balancing.db")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY", oldData);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY", oldRuntime);
            Environment.SetEnvironmentVariable("ROUTER_BALANCING_TEST_BACKEND_ROOT", oldBackend);
            await LegacyMigrationCleanup.StopProcessesAsync(install);
            await LegacyMigrationCleanup.StopProcessesAsync(generation);
        }
    }

    private static async Task PublishPayloadAsync(string install)
    {
        await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
            "router balancing test/Fixtures/LegacyHealthApp/LegacyHealthApp.csproj",
            Path.Combine(install, "App"), "Debug");
        await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
            "router balancing test/Fixtures/LegacyHealthApp/LegacyHealthApp.csproj",
            Path.Combine(install, "Owner"), "Debug", "-p:AssemblyName=RouterBalancing.SocketOwner");
        await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
            "router balancing test/Fixtures/LegacyHealthApp/LegacyHealthApp.csproj",
            Path.Combine(install, "Keeper"), "Debug", "-p:AssemblyName=RouterBalancing.Keeper");
        File.Copy(Path.Combine(install, "Owner", "hostfxr.dll"),
            Path.Combine(install, "Keeper", "hostfxr.dll"), overwrite: true);
        await LegacyReleasedUpdateAcceptanceTests.PublishAsync(
            "src/RouterBalancing.LegacyMigrationBootstrap/RouterBalancing.LegacyMigrationBootstrap.csproj",
            install, "Debug", "-p:SelfContained=true");
        var legacy = await LegacyReleasedFixture.EnsureReleasedV1124Async();
        File.Copy(Path.Combine(legacy, "router-balancing.runtimeconfig.json"),
            Path.Combine(install, "router-balancing.runtimeconfig.json"), overwrite: true);
        File.Copy(Path.Combine(legacy, "hostfxr.dll"), Path.Combine(install, "hostfxr.dll"), overwrite: true);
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
            Assert.True(process.HasExited, $"Nested process {expected.ProcessId} is still running.");
        }
        catch (ArgumentException) { }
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

    private sealed record ProcessEvidence(int ProcessId, long StartedUtcTicks);
}
