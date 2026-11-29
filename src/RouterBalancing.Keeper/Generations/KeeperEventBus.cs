using Google.Protobuf;
using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.Keeper.Generations;

/// <summary>Bounded event journal của một Keeper để Owner relay theo generation và event ID.</summary>
public sealed class KeeperEventBus
{
    private const int MaxEvents = 1024;
    private readonly object _sync = new();
    private readonly Queue<KeeperEvent> _events = [];
    private ulong _nextEventId = 1;

    /// <summary>Thêm event metadata đã redact vào journal hữu hạn.</summary>
    public KeeperEvent Publish(string area, ByteString payload)
    {
        ArgumentException.ThrowIfNullOrEmpty(area);
        ArgumentNullException.ThrowIfNull(payload);
        lock (_sync)
        {
            var item = new KeeperEvent { EventId = _nextEventId++, Area = area, Payload = payload };
            _events.Enqueue(item);
            while (_events.Count > MaxEvents) _events.Dequeue();
            return item.Clone();
        }
    }

    /// <summary>Đọc các event sau cursor và thuộc area allowlist.</summary>
    public IReadOnlyList<KeeperEvent> Snapshot(ulong afterEventId, IReadOnlyCollection<string> areas)
    {
        ArgumentNullException.ThrowIfNull(areas);
        var accepted = new HashSet<string>(areas, StringComparer.Ordinal);
        lock (_sync)
            return _events.Where(item => item.EventId > afterEventId && accepted.Contains(item.Area))
                .Select(item => item.Clone()).ToArray();
    }
}
