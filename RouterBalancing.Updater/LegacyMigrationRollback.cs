namespace RouterBalancing.Updater;

/// <summary>Cleanup rollback dùng chung; bootstrapper có thể trì hoãn legacy relaunch để tránh bootstrap loop.</summary>
internal static class LegacyMigrationRollback
{
    internal static void Execute(bool deferLegacyRestore, Action cleanup, Action relaunchLegacy)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        ArgumentNullException.ThrowIfNull(relaunchLegacy);
        cleanup();
        if (!deferLegacyRestore) relaunchLegacy();
    }
}
