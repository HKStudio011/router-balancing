using System.Text.Json;
using RouterBalancing.Updater;

namespace router_balancing_test.Update;

/// <summary>Kiểm tra bridge từ flat legacy layout sang stable Owner/keeper layout.</summary>
public sealed class LegacyGenerationMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rb-migration-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Migration_StartsOwnerBeforeRepointingStableLauncher()
    {
        var legacy = CreateLegacy();
        var coordinator = CreateCoordinator();
        var calls = new List<string>();

        await coordinator.MigrateAsync(
            () => { calls.Add("owner"); return Task.CompletedTask; },
            path => { calls.Add("repoint:" + path); return Task.CompletedTask; },
            path => { calls.Add("rollback:" + path); return Task.CompletedTask; });

        Assert.Equal(LegacyMigrationState.Completed, coordinator.State);
        Assert.Equal("owner", calls[0]);
        Assert.StartsWith("repoint:", calls[1]);
        Assert.Equal("legacy", File.ReadAllText(legacy));
        Assert.DoesNotContain(calls, call => call.StartsWith("rollback:"));
    }

    [Fact]
    public async Task FailureBeforeActivation_KeepsLegacyLauncherAndPayload()
    {
        var legacy = CreateLegacy();
        var coordinator = CreateCoordinator();
        var repointed = false;
        var rolledBack = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.MigrateAsync(
            () => throw new InvalidOperationException("start failed"),
            path => { repointed = true; return Task.CompletedTask; },
            path => { rolledBack = true; return Task.CompletedTask; }));

        Assert.Equal(LegacyMigrationState.RolledBack, coordinator.State);
        Assert.False(repointed);
        Assert.True(rolledBack);
        Assert.Equal("legacy", File.ReadAllText(legacy));
    }

    [Fact]
    public async Task RepointFailure_RestoresLegacyLauncherOffline()
    {
        CreateLegacy();
        var coordinator = CreateCoordinator();
        var stableLauncher = Path.Combine(_root, "stable-launcher.exe");
        File.WriteAllText(stableLauncher, "new-owner");

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.MigrateAsync(
            () => Task.CompletedTask,
            path => throw new InvalidOperationException("repoint failed"),
            path => { File.Copy(path, stableLauncher, overwrite: true); return Task.CompletedTask; }));

        Assert.Equal(LegacyMigrationState.RolledBack, coordinator.State);
        Assert.Equal("legacy", File.ReadAllText(stableLauncher));
    }

    [Fact]
    public async Task SuccessfulMigration_WritesOwnerLaunchMetadata()
    {
        CreateLegacy();
        var coordinator = new LegacyMigrationCoordinator(Path.Combine(_root, "legacy"),
            Path.Combine(_root, "legacy", "router-balancing.exe"),
            new OwnerLaunchRecord("generation", "package", "signature", "public-key", 8317),
            runtimeStateDirectory: _root);

        await coordinator.MigrateAsync(() => Task.CompletedTask,
            _ => Task.CompletedTask, _ => Task.CompletedTask);

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(_root, "owner-launch.json")));
        Assert.Equal("generation", document.RootElement.GetProperty("generationDirectory").GetString());
        Assert.Equal(8317, document.RootElement.GetProperty("port").GetInt32());
    }

    [Fact]
    public async Task JournalFailureAfterCommittedLaunchRecord_DoesNotRollbackGeneration()
    {
        CreateLegacy();
        var coordinator = new LegacyMigrationCoordinator(Path.Combine(_root, "legacy"),
            Path.Combine(_root, "legacy", "router-balancing.exe"),
            new OwnerLaunchRecord("generation", "package", "signature", "public-key", 8317),
            runtimeStateDirectory: _root);
        var journalPath = Path.Combine(_root, "legacy", "legacy-migration.json");
        var rolledBack = false;

        await coordinator.MigrateAsync(() => Task.CompletedTask,
            _ =>
            {
                File.Delete(journalPath);
                Directory.CreateDirectory(journalPath);
                return Task.CompletedTask;
            },
            _ => { rolledBack = true; return Task.CompletedTask; });

        Assert.Equal(LegacyMigrationState.Completed, coordinator.State);
        Assert.False(rolledBack);
        Assert.True(File.Exists(Path.Combine(_root, "owner-launch.json")));
    }

    [Fact]
    public async Task Migration_AcceptsLegacyDirectoryWithTrailingSeparator()
    {
        CreateLegacy();
        var legacyDirectory = Path.Combine(_root, "legacy") + Path.DirectorySeparatorChar;
        var coordinator = new LegacyMigrationCoordinator(legacyDirectory,
            Path.Combine(legacyDirectory, "router-balancing.exe"));

        await coordinator.MigrateAsync(() => Task.CompletedTask,
            _ => Task.CompletedTask, _ => Task.CompletedTask);

        Assert.Equal(LegacyMigrationState.Completed, coordinator.State);
    }

    [Fact]
    public void DeferredFlag_WithoutValue_IsParsed()
    {
        var parsed = LegacyMigrationArguments.Parse(
            ["--migrate-legacy", "--legacy-dir", @"C:\legacy", "--defer-legacy-restore"]);

        Assert.True(parsed.DeferLegacyRestore);
        Assert.Equal(@"C:\legacy", parsed.Values["--legacy-dir"]);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void Rollback_DeferredFlag_ControlsOnlyLegacyRelaunch(bool deferred, int expectedRelaunches)
    {
        var cleanupCalls = 0;
        var relaunchCalls = 0;

        LegacyMigrationRollback.Execute(deferred,
            () => cleanupCalls++,
            () => relaunchCalls++);

        Assert.Equal(1, cleanupCalls);
        Assert.Equal(expectedRelaunches, relaunchCalls);
    }

    private string CreateLegacy()
    {
        Directory.CreateDirectory(_root);
        var legacyDirectory = Path.Combine(_root, "legacy");
        Directory.CreateDirectory(legacyDirectory);
        var executable = Path.Combine(legacyDirectory, "router-balancing.exe");
        File.WriteAllText(executable, "legacy");
        return executable;
    }

    private LegacyMigrationCoordinator CreateCoordinator() => new(
        Path.Combine(_root, "legacy"), Path.Combine(_root, "legacy", "router-balancing.exe"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
