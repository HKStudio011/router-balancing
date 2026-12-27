using Google.Protobuf;
using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.Keeper.Generations;

/// <summary>Bounded event journal của một Keeper để Owner relay theo generation và event ID.</summary>
public sealed class KeeperEventBus
{
    private const int MaxEvents = 1024;
    private const int MonitorBudget = 4 * 1024 * 1024;
    private readonly object _sync = new();
    private Queue<KeeperEvent> _events = [];
    private ulong _nextEventId = 1;
    private int _monitorBytes;
    private readonly HashSet<ulong> _evicted = [];

    /// <summary>Chỉ journal monitor giữ thêm giới hạn byte; trace/log giữ hành vi hiện có.</summary>
    public bool PublishMonitor(ByteString payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        lock (_sync) return AddLocked("monitor", payload) is not null;
    }

    /// <summary>Thêm event metadata đã redact vào journal hữu hạn.</summary>
    public KeeperEvent Publish(string area, ByteString payload)
    {
        ArgumentException.ThrowIfNullOrEmpty(area);
        ArgumentNullException.ThrowIfNull(payload);
        lock (_sync)
            return AddLocked(area, payload)
                   ?? throw new ArgumentException("Monitor payload exceeds the journal byte budget.", nameof(payload));
    }

    private KeeperEvent? AddLocked(string area, ByteString payload)
    {
        if (area == "monitor")
        {
            if (payload.Length > MonitorBudget) return null;
            if (_monitorBytes + payload.Length > MonitorBudget)
            {
                var monitorEvents = _events.Where(e => e.Area == "monitor").OrderBy(e => e.EventId).ToArray();
                for (var i = 0; i < monitorEvents.Length && _monitorBytes + payload.Length > MonitorBudget; i++)
                {
                    _monitorBytes -= monitorEvents[i].Payload.Length;
                    _evicted.Add(monitorEvents[i].EventId);
                }
            }
        }

        var item = new KeeperEvent { EventId = _nextEventId++, Area = area, Payload = payload };
        _events.Enqueue(item);
        while (_events.Count > MaxEvents)
        {
            var removed = _events.Dequeue();
            if (removed.Area == "monitor" && !_evicted.Contains(removed.EventId))
                _monitorBytes -= removed.Payload.Length;
            _evicted.Add(removed.EventId);
        }
        if (area == "monitor") _monitorBytes += payload.Length;
        return item.Clone();
    }

    /// <summary>Đọc các event sau cursor và thuộc area allowlist.</summary>
    public IReadOnlyList<KeeperEvent> Snapshot(ulong afterEventId, IReadOnlyCollection<string> areas)
    {
        ArgumentNullException.ThrowIfNull(areas);
        var accepted = new HashSet<string>(areas, StringComparer.Ordinal);
        lock (_sync)
        {
            var retained = new Queue<KeeperEvent>();
            foreach (var item in _events)
                if (!_evicted.Contains(item.EventId)) retained.Enqueue(item);
            _events = retained;
            _evicted.Clear();
            return _events.Where(item => item.EventId > afterEventId && accepted.Contains(item.Area))
                .Select(item => item.Clone()).ToArray();
        }
    }
}
