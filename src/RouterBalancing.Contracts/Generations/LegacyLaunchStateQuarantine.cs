namespace RouterBalancing.Contracts.Generations;

/// <summary>Tách launch/role state của generation bị rollback khỏi đường start legacy.</summary>
public static class LegacyLaunchStateQuarantine
{
    private static readonly string[] StateFiles =
    [
        "owner-launch.json",
        "current-generation.json",
        "runtime/owner-epoch",
        "runtime/ui-owner.json",
        "runtime/updater-owner.json",
    ];

    /// <summary>
    /// Move chỉ launch/role records đã biết sang quarantine, giữ nguyên DB, settings và dữ liệu ngưởi dùng.
    /// </summary>
    /// <param name="stateDirectory">Runtime state directory của App/Owner.</param>
    /// <returns>Thư mục quarantine mới, hoặc <see langword="null"/> khi không có state cần move.</returns>
    public static string? Quarantine(string stateDirectory) => Quarantine(stateDirectory, null);

    /// <summary>Quarantine và báo path ngay khi tạo để caller rollback được cả lỗi move giữa chừng.</summary>
    public static string? Quarantine(string stateDirectory, Action<string>? onQuarantineCreated)
    {
        ArgumentException.ThrowIfNullOrEmpty(stateDirectory);
        var fullStateDirectory = Path.GetFullPath(stateDirectory);
        if (!StateFiles.Any(relative => File.Exists(Path.Combine(fullStateDirectory,
                relative.Replace('/', Path.DirectorySeparatorChar)))))
            return null;

        var quarantine = Path.Combine(fullStateDirectory, "legacy-rollback-state",
            $"{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(quarantine);
        onQuarantineCreated?.Invoke(quarantine);
        foreach (var relative in StateFiles)
        {
            var normalized = relative.Replace('/', Path.DirectorySeparatorChar);
            var source = Path.Combine(fullStateDirectory, normalized);
            if (!File.Exists(source)) continue;
            var destination = Path.Combine(quarantine, normalized);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Move(source, destination);
        }
        return quarantine;
    }
}
