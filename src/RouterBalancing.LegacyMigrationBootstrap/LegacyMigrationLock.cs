namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>File-share lock serialize decision → commit/rollback và stable launch.</summary>
public static class LegacyMigrationLock
{
    private const string DefaultName = "router-balancing-legacy-migration";

    /// <summary>Acquire lock; handle có thể đóng trên bất kỳ thread nào sau `await`.</summary>
    public static IDisposable Acquire(TimeSpan timeout, string? name = null)
    {
        var mutexName = name ?? DefaultName;
#if DEBUG
        if (name is null) mutexName += "-debug";
#endif
        var path = Path.Combine(Path.GetTempPath(), mutexName + ".lock");
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                return new Releaser(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            catch (IOException)
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("Another legacy migration is still running.");
                Thread.Sleep(50);
            }
        }
    }

    private sealed class Releaser(FileStream stream) : IDisposable
    {
        private FileStream? _stream = stream;
        public void Dispose() => Interlocked.Exchange(ref _stream, null)?.Dispose();
    }
}
