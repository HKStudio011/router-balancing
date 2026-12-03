using RouterBalancing.LegacyMigrationBootstrap;

if (args is ["--restore", ..])
{
    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var index = 1; index < args.Length; index += 2)
    {
        if (index + 1 >= args.Length) throw new ArgumentException("Restore arguments are incomplete.");
        values.Add(args[index], args[index + 1]);
    }
    string Required(string name) => values.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value)
        ? value : throw new ArgumentException($"Missing {name} argument.");
    var restoreState = Required("--state-directory");
    var watcher = new LegacyRestoreWatcher(Required("--install-root"), restoreState,
        new SystemMigrationProcessRunner(), new MigrationOutcomeStore(restoreState));
    using var restoreLock = LegacyMigrationLock.Acquire(TimeSpan.FromMinutes(15));
    await LegacyRestorePending.WaitForClearAsync(restoreState, TimeSpan.FromMinutes(15), CancellationToken.None);
    return await watcher.RunAsync(int.Parse(Required("--parent-pid")),
        values.TryGetValue("--release-id", out var releaseId) ? releaseId : null,
        CancellationToken.None);
}

var stateDirectory = Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY")
    is { Length: > 0 } isolated ? isolated : Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "router-balancing");
var orchestrator = new LegacyMigrationOrchestrator(AppContext.BaseDirectory, stateDirectory,
    new SystemMigrationProcessRunner(), new MigrationOutcomeStore(stateDirectory));
using var migrationLock = LegacyMigrationLock.Acquire(TimeSpan.FromMinutes(15));
await LegacyRestorePending.WaitForClearAsync(stateDirectory, TimeSpan.FromMinutes(15), CancellationToken.None);
return await orchestrator.RunAsync(CancellationToken.None);
