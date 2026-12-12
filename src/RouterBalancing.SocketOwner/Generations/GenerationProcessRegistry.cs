using System.Diagnostics;

namespace RouterBalancing.SocketOwner.Generations;

/// <summary>Process đã start cùng generation identity và start-time chống PID reuse.</summary>
public sealed class GenerationProcessHandle : IDisposable
{
    private readonly Process _process;

    internal GenerationProcessHandle(Guid generationId, Process process)
    {
        GenerationId = generationId;
        _process = process;
        ProcessId = process.Id;
        StartedUtcTicks = process.StartTime.ToUniversalTime().Ticks;
    }

    public Guid GenerationId { get; }
    public int ProcessId { get; }
    public long StartedUtcTicks { get; }

    /// <summary>Chờ process exit trong giới hạn của test/retire operation.</summary>
    public async Task<bool> WaitForExitAsync(TimeSpan timeout)
    {
        try
        {
            await _process.WaitForExitAsync().WaitAsync(timeout);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    internal async Task StopIfIdentityMatchesAsync(TimeSpan? gracefulTimeout = null)
    {
        if (gracefulTimeout is not null && await WaitForExitAsync(gracefulTimeout.Value)) return;
        if (gracefulTimeout is not null)
            Console.Error.WriteLine($"Generation {GenerationId} did not exit within {gracefulTimeout.Value}; forcing registered-process stop.");
        try
        {
            using var current = Process.GetProcessById(ProcessId);
            if (current.StartTime.ToUniversalTime().Ticks != StartedUtcTicks) return;
            if (!current.HasExited) current.Kill(entireProcessTree: true);
            await current.WaitForExitAsync();
        }
        catch (ArgumentException)
        {
            // Process đã exit trước retire.
        }
        catch (InvalidOperationException)
        {
            // Process đã exit giữa identity check và stop.
        }
    }

    /// <summary>Giải phóng handle nhưng không kill process đang drain.</summary>
    public void Dispose() => _process.Dispose();
}

/// <summary>Registered process lifetime; không quét/kill theo AppDir và không gắn vào UI job.</summary>
public sealed class GenerationProcessRegistry : IDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<Guid, GenerationProcessHandle> _processes = [];

    /// <summary>Đăng ký một process cho generation duy nhất.</summary>
    public void Register(GenerationProcessHandle process)
    {
        ArgumentNullException.ThrowIfNull(process);
        lock (_sync)
        {
            if (!_processes.TryAdd(process.GenerationId, process))
                throw new InvalidOperationException("A process is already registered for this generation.");
        }
    }

    /// <summary>Kiểm tra registered identity, không dùng PID một mình làm bằng chứng.</summary>
    public bool Contains(Guid generationId, int processId, long startedUtcTicks)
    {
        lock (_sync)
            return _processes.TryGetValue(generationId, out var process)
                && process.ProcessId == processId && process.StartedUtcTicks == startedUtcTicks;
    }

    /// <summary>Retire đúng process identity/start-time đã đăng ký.</summary>
    public async Task RetireAsync(Guid generationId, TimeSpan? gracefulTimeout = null)
    {
        GenerationProcessHandle? process;
        lock (_sync)
        {
            _processes.Remove(generationId, out process);
        }
        if (process is not null)
        {
            try { await process.StopIfIdentityMatchesAsync(gracefulTimeout); }
            finally { process.Dispose(); }
        }
    }

    /// <summary>Retire toàn bộ registered processes theo operator stop.</summary>
    public async Task RetireAllAsync(TimeSpan? gracefulTimeout = null)
    {
        Guid[] generationIds;
        lock (_sync) generationIds = _processes.Keys.ToArray();
        foreach (var generationId in generationIds)
            await RetireAsync(generationId, gracefulTimeout);
    }

    /// <summary>Đóng managed handles; process còn sống được để lại theo generation lifetime.</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            foreach (var process in _processes.Values) process.Dispose();
            _processes.Clear();
        }
    }
}
