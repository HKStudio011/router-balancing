using System.Text.Json;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Logging;
using RouterBalancing.SocketOwner.ControlPlane;

namespace router_balancing.Services;

/// <summary>Relay trace/log thật từ mọi Keeper generations vào MAUI stores.</summary>
public sealed class OwnerEventRelay : IDisposable
{
    private readonly IOwnerControlClient _owner;
    private readonly ITraceFeed _trace;
    private readonly ILogService _log;
    private readonly Dictionary<string, ulong> _cursors = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    /// <summary>Tạo relay cho UI stores dùng chung với engine.</summary>
    private readonly ApiMonitorStore? _monitor;

    public OwnerEventRelay(IOwnerControlClient owner, ITraceFeed trace, ILogService log, ApiMonitorStore? monitor = null)
    {
        _owner = owner;
        _trace = trace;
        _log = log;
        _monitor = monitor;
    }

    /// <summary>Bắt đầu polling event journal theo generation cursor.</summary>
    public void Start() => _loop ??= Task.Run(RunAsync);

    private async Task RunAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var status = await _owner.GetStatusAsync(_cts.Token);
                var events = new List<KeeperEvent>();
                if (status.GenerationIds.Count == 0)
                {
                    // Owner cũ chưa có membership: tương thích bằng full snapshot + local
                    // cursor filter, không bao giờ nâng global watermark làm mất event mới.
                    events.AddRange(await _owner.WatchEventsAsync(0, ["trace", "log", "monitor"], generationId: null, _cts.Token));
                }
                else
                {
                    foreach (var generationId in status.GenerationIds.OrderBy(id => id, StringComparer.Ordinal))
                    {
                        var afterEventId = _cursors.GetValueOrDefault(generationId);
                        events.AddRange(await _owner.WatchEventsAsync(
                            afterEventId, ["trace", "log", "monitor"], generationId, _cts.Token));
                    }
                }
                foreach (var item in events.GroupBy(e => e.GenerationId, StringComparer.Ordinal)
                             .OrderBy(g => g.Key, StringComparer.Ordinal)
                             .SelectMany(g => g.OrderBy(e => e.EventId)))
                {
                    var cursor = _cursors.GetValueOrDefault(item.GenerationId);
                    if (item.EventId <= cursor) continue;
                    _cursors[item.GenerationId] = item.EventId;
                    switch (item.Area)
                    {
                        case "trace":
                            var trace = JsonSerializer.Deserialize<TraceEvent>(item.Payload.ToByteArray());
                            if (trace is not null) _trace.Publish(trace);
                            break;
                        case "monitor" when _monitor is not null && item.Area == "monitor":
                            var snapshot = JsonSerializer.Deserialize<MonitorSnapshot>(item.Payload.ToByteArray());
                            if (snapshot is not null) _monitor.ImportRemote(snapshot with { GenerationId = item.GenerationId, EventId = item.EventId });
                            break;
                        case "log":
                            var log = JsonSerializer.Deserialize<LogEntry>(item.Payload.ToByteArray());
                            if (log is not null) _log.Notify(log);
                            break;
                    }
                }
                if (status.GenerationIds.Count > 0)
                {
                    // Membership mới đã được poll xong: generation biến mất khỏi registry
                    // không thể trả thêm event, nên cursor retired được prune an toàn.
                    foreach (var retired in _cursors.Keys
                        .Where(id => !status.GenerationIds.Contains(id, StringComparer.Ordinal)).ToList())
                        _cursors.Remove(retired);
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _log.Error("Owner event relay failed.", ex);
            }
            try { await Task.Delay(1000, _cts.Token); }
            catch (OperationCanceledException) { }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _cts.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        _cts.Dispose();
    }
}
