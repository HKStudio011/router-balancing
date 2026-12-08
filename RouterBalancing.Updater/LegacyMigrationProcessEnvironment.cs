using System.Diagnostics;

namespace RouterBalancing.Updater;

/// <summary>Giữ DB/settings ở persistent directory khi runtime state được tách riêng cho migration.</summary>
internal static class LegacyMigrationProcessEnvironment
{
    internal static void Configure(ProcessStartInfo start, string runtimeStateDirectory,
        string? inheritedPersistentDataDirectory)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentException.ThrowIfNullOrEmpty(runtimeStateDirectory);
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] =
            string.IsNullOrEmpty(inheritedPersistentDataDirectory)
                ? runtimeStateDirectory
                : inheritedPersistentDataDirectory;
        start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = runtimeStateDirectory;
    }
}
