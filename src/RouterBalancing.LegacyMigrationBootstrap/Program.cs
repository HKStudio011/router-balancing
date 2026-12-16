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
    try
    {
        using var restoreLock = LegacyMigrationLock.Acquire(TimeSpan.FromMinutes(15));
        var parentStartedUtcTicks = values.TryGetValue("--parent-started-utc-ticks", out var ticks)
            ? long.Parse(ticks) : (long?)null;
        // Restore watcher sở hữu pending marker; chỉ decisions mới phải chờ marker clear.
        return await watcher.RunAsync(int.Parse(Required("--parent-pid")), parentStartedUtcTicks,
            values.TryGetValue("--release-id", out var releaseId) ? releaseId : null,
            values.GetValueOrDefault("--download-previous") == "true", CancellationToken.None);
    }
    catch (Exception ex)
    {
        var recoveryReleaseId = values.TryGetValue("--release-id", out var value) ? value : null;
        var persisted = await watcher.WriteRecoveryAsync(recoveryReleaseId, ex, CancellationToken.None);
        if (persisted) LegacyRestorePending.Complete(restoreState);
        return 1;
    }
}

var stateDirectory = Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY")
    is { Length: > 0 } runtime ? Path.GetFullPath(runtime)
    : Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY")
        is { Length: > 0 } isolated ? isolated : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "router-balancing");
var orchestrator = new LegacyMigrationOrchestrator(AppContext.BaseDirectory, stateDirectory,
    new SystemMigrationProcessRunner(), new MigrationOutcomeStore(stateDirectory));
try
{
    using var migrationLock = await LegacyRestorePending.AcquireAfterRestoreAsync(
        stateDirectory, TimeSpan.FromMinutes(15), CancellationToken.None);
    return await orchestrator.RunAsync(CancellationToken.None);
}
catch (TimeoutException ex)
{
    return await orchestrator.WriteRecoveryAsync(ex.Message, CancellationToken.None);
}
