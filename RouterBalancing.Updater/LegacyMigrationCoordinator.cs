using System.Text.Json;

namespace RouterBalancing.Updater;

/// <summary>Trạng thái bridge migration từ flat legacy layout.</summary>
internal enum LegacyMigrationState
{
    Legacy,
    StartingOwner,
    OwnerStarted,
    Completed,
    RolledBack,
}

/// <summary>Bridge N→N+1: cho phép disconnect cuối, giữ offline rollback và stable launcher.</summary>
internal sealed class LegacyMigrationCoordinator
{
    private readonly string _legacyDirectory;
    private readonly string _legacyExecutable;
    private readonly string _stableLauncher;
    private readonly string _journalPath;

    internal LegacyMigrationCoordinator(string legacyDirectory, string legacyExecutable)
    {
        _legacyDirectory = Path.GetFullPath(legacyDirectory);
        _legacyExecutable = Path.GetFullPath(legacyExecutable);
        var installRoot = Directory.GetParent(_legacyDirectory)
            ?? throw new ArgumentException("Legacy directory must have an install root.", nameof(legacyDirectory));
        _stableLauncher = Path.Combine(installRoot.FullName, "router-balancing.exe");
        _journalPath = Path.Combine(installRoot.FullName, "legacy-migration.json");
    }

    internal LegacyMigrationState State { get; private set; } = LegacyMigrationState.Legacy;

    internal async Task MigrateAsync(Func<Task> startOwnerAndFirstKeeper,
        Func<string, Task> repointStableLauncher, Func<string, Task> restoreLegacyLauncher)
    {
        ArgumentNullException.ThrowIfNull(startOwnerAndFirstKeeper);
        ArgumentNullException.ThrowIfNull(repointStableLauncher);
        ArgumentNullException.ThrowIfNull(restoreLegacyLauncher);
        if (!File.Exists(_legacyExecutable) || !Path.GetFullPath(_legacyExecutable).StartsWith(
            _legacyDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Actual legacy executable is required for bridge migration.");
        try
        {
            State = LegacyMigrationState.StartingOwner;
            WriteJournal();
            await startOwnerAndFirstKeeper();
            State = LegacyMigrationState.OwnerStarted;
            WriteJournal();
            await repointStableLauncher(_stableLauncher);
            State = LegacyMigrationState.Completed;
            WriteJournal();
        }
        catch
        {
            await restoreLegacyLauncher(_legacyExecutable);
            State = LegacyMigrationState.RolledBack;
            WriteJournal();
            throw;
        }
    }

    private void WriteJournal() =>
        File.WriteAllText(_journalPath, JsonSerializer.Serialize(new { State = State.ToString() }));
}
