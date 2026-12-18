namespace RouterBalancing.Core.Storage;

/// <summary>Định vị thư mục dữ liệu app — file DB nằm trong AppData theo spec.</summary>
public static class StoragePathProvider
{
    /// <summary>Thư mục dữ liệu: %AppData%/router-balancing.</summary>
    public static string GetDataDirectory() =>
        Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY") is { Length: > 0 } overrideDirectory
            ? Path.GetFullPath(overrideDirectory)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "router-balancing");

    /// <summary>Runtime role/epoch/update state tách khỏi DB/settings; fallback giữ layout cũ.</summary>
    public static string GetRuntimeDirectory() => ResolveRuntimeDirectory(
        Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY"), GetDataDirectory());

    internal static string ResolveRuntimeDirectory(string? overrideDirectory, string persistentDirectory) =>
        overrideDirectory is { Length: > 0 }
            ? Path.GetFullPath(overrideDirectory)
            : Path.GetFullPath(persistentDirectory);

    /// <summary>Đường dẫn file SQLite: %AppData%/router-balancing/router-balancing.db.</summary>
    public static string GetDatabasePath() =>
        Path.Combine(GetDataDirectory(), "router-balancing.db");

    /// <summary>
    /// Đường dẫn snapshot hàng đợi: %AppData%/router-balancing/queue-snapshot.json —
    /// persist request chưa dispatch trước khi app restart cài update (spec §8).
    /// </summary>
    public static string GetQueueSnapshotPath() =>
        Path.Combine(GetDataDirectory(), "queue-snapshot.json");
}
