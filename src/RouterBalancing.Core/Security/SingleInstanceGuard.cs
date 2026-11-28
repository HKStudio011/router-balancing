namespace RouterBalancing.Core.Security;

/// <summary>Vai trò cần single-instance riêng; Keeper generations không dùng mutex này.</summary>
public enum AgentRole
{
    /// <summary>Legacy single-process app.</summary>
    LegacyApp,

    /// <summary>MAUI UI.</summary>
    Ui,

    /// <summary>Socket Owner ổn định.</summary>
    SocketOwner,
}

/// <summary>Named mutex theo role, cho phép UI + Socket Owner + nhiều Keeper generations.</summary>
public static class SingleInstanceGuard
{
#if DEBUG
    private const string MutexName = "router-balancing-single-instance-debug";
#else
    private const string MutexName = "router-balancing-single-instance";
#endif
    private static readonly Dictionary<AgentRole, Mutex> Mutexes = [];
    private static readonly object Sync = new();

    /// <summary>True nếu role này là instance đầu tiên; false nếu mutex role đã tồn tại.</summary>
    public static bool TryAcquire(AgentRole role = AgentRole.LegacyApp)
    {
        lock (Sync)
        {
            if (Mutexes.ContainsKey(role)) return false;
            var suffix = role switch
            {
                AgentRole.Ui => "-ui",
                AgentRole.SocketOwner => "-owner",
                _ => string.Empty,
            };
            var mutex = new Mutex(initiallyOwned: false, MutexName + suffix, out var createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                return false;
            }
            Mutexes[role] = mutex;
            return true;
        }
    }

    /// <summary>Giải mutex của một role.</summary>
    public static void Release(AgentRole role)
    {
        lock (Sync)
        {
            if (Mutexes.Remove(role, out var mutex)) mutex.Dispose();
        }
    }

    /// <summary>Giải toàn bộ role mutex — dùng trong test.</summary>
    public static void Release()
    {
        lock (Sync)
        {
            foreach (var mutex in Mutexes.Values) mutex.Dispose();
            Mutexes.Clear();
        }
    }
}
