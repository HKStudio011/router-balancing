namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Marker giữ quyền handoff giữa parent và restore watcher sau khi parent nhả lock.</summary>
public static class LegacyRestorePending
{
    /// <summary>Đánh dấu restore đang chờ để decision tiếp theo không migrate chồng lên.</summary>
    public static async Task MarkAsync(string stateDirectory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(stateDirectory);
        await File.WriteAllTextAsync(Path.Combine(stateDirectory, "legacy-restore-pending"), "pending", cancellationToken);
    }

    /// <summary>Chờ watcher/outcome hoàn tất rồi mới re-resolve StableLaunch.</summary>
    public static async Task WaitForClearAsync(string stateDirectory, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (File.Exists(Path.Combine(stateDirectory, "legacy-restore-pending")))
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("A previous legacy restore is still pending.");
            await Task.Delay(50, cancellationToken);
        }
    }

    /// <summary>Acquire theo acquire-check-release-wait, không giữ lock khi chờ watcher.</summary>
    public static async Task<IDisposable> AcquireAfterRestoreAsync(string stateDirectory, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("A legacy restore is still pending.");
            var handle = LegacyMigrationLock.Acquire(remaining);
            if (!IsPending(stateDirectory)) return handle;
            handle.Dispose();
            await WaitForClearAsync(stateDirectory, remaining, cancellationToken);
        }
    }

    /// <summary>True khi restore watcher vẫn giữ quyền handoff.</summary>
    public static bool IsPending(string stateDirectory) =>
        File.Exists(Path.Combine(stateDirectory, "legacy-restore-pending"));

    /// <summary>Xóa marker sau khi outcome/fallback đã được ghi.</summary>
    public static void Complete(string stateDirectory)
    {
        var path = Path.Combine(stateDirectory, "legacy-restore-pending");
        if (File.Exists(path)) File.Delete(path);
    }
}
