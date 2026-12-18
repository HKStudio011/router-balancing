using RouterBalancing.Core.Logging;

namespace RouterBalancing.Core.Engine;

/// <summary>
/// Triển khai <see cref="ITraceFeed"/>: ring buffer cap 200 (drop oldest) + map
/// request chưa terminal — mutation dưới lock, invoke <see cref="Published"/> ngoài lock.
/// </summary>
public sealed class TraceFeed(ILogService log) : ITraceFeed
{
    /// <summary>Số event tối đa ring giữ lại — theo spec Live Request Trace.</summary>
    private const int RingCap = 200;
    private const int DeliveryQueueCap = 1024;

    private readonly record struct QueuedDelivery(int Epoch, TraceEvent Event);

    private readonly object _gate = new();
    private readonly Queue<TraceEvent> _ring = new();
    private readonly Dictionary<string, TraceEvent> _active = new();
    private readonly Queue<QueuedDelivery> _deliveryQueue = new();
    private bool _deliveryActive;
    private int _deliveryEpoch;

    [ThreadStatic]
    private static TraceFeed? _activeDrain;

    /// <inheritdoc />
    public event Action<TraceEvent>? Published;

    /// <inheritdoc />
    public void Publish(TraceEvent e)
    {
        // Contract: method này không bao giờ ném exception ra caller — mọi lỗi được
        // nuốt sau khi đã log, vì publisher (dispatcher) không được phép fail vì UI feed.
        try
        {
            var startDrain = false;
            lock (_gate)
            {
                _ring.Enqueue(e);
                // Drop oldest: giữ đúng 200 — UI chỉ cần trace gần đây.
                while (_ring.Count > RingCap)
                    _ring.Dequeue();

                // Terminal → remove; còn lại → upsert latest event của request.
                if (e.Stage is TraceStage.Finished or TraceStage.Canceled)
                    _active.Remove(e.RequestId);
                else
                    _active[e.RequestId] = e;

                // FIFO được enqueue cùng critical section với ring nên delivery order khớp
                // ring order. Backpressure chờ ngoài phần subscriber, không giữ lock này.
                // Reentrant publish được phép vượt cap thay vì tự chờ chính drain đang chạy.
                if (!ReferenceEquals(_activeDrain, this))
                {
                    while (_deliveryQueue.Count >= DeliveryQueueCap)
                        Monitor.Wait(_gate);
                }
                _deliveryQueue.Enqueue(new QueuedDelivery(_deliveryEpoch, e));
                if (!_deliveryActive)
                {
                    _deliveryActive = true;
                    startDrain = true;
                }
            }
            if (startDrain) DrainDeliveryQueue();
        }
        catch (Exception ex)
        {
            SafeLogError(ex);
        }
    }

    private void DrainDeliveryQueue()
    {
        _activeDrain = this;
        try
        {
            while (true)
            {
                QueuedDelivery item;
                lock (_gate)
                {
                    if (_deliveryQueue.Count == 0)
                    {
                        _deliveryActive = false;
                        return;
                    }
                    item = _deliveryQueue.Dequeue();
                    // Nhả một slot backpressure cho publisher đang chờ ngoài ring lock.
                    Monitor.PulseAll(_gate);
                }

                // Purge chỉ xóa queue/epoch, không cắt subscriber đang chạy; mọi event cũ
                // còn lại sau đó đều bị bỏ qua nên không delivery sau purge.
                if (item.Epoch == _deliveryEpoch) Deliver(item.Event);
            }
        }
        finally
        {
            _activeDrain = null;
            lock (_gate)
            {
                if (_deliveryQueue.Count > 0)
                {
                    // Lỗi không mong đợi không được bỏ queue với _deliveryActive=true.
                    // Drain mới chạy ngoài lock và chỉ khi còn việc thật.
                    _ = Task.Run(DrainDeliveryQueue);
                }
                else
                {
                    _deliveryActive = false;
                }
            }
        }
    }

    private void Deliver(TraceEvent e)
    {
        try
        {
            Published?.Invoke(e);
        }
        catch (Exception ex)
        {
            SafeLogError(ex);
        }
    }

    private void SafeLogError(Exception ex)
    {
        try
        {
            log.Error("TraceFeed: Publish failed", ex);
        }
        catch
        {
            // intentional swallow — không còn chỗ report mà không phá contract Publish.
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<TraceEvent> Snapshot()
    {
        lock (_gate)
            return new List<TraceEvent>(_ring);
    }

    /// <inheritdoc />
    public void PurgeAll()
    {
        lock (_gate)
        {
            _ring.Clear();
            _active.Clear();
            _deliveryQueue.Clear();
            _deliveryEpoch++;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>
    /// Ảnh chụp các request chưa terminal (latest event theo RequestId) — internal
    /// để unit test đọc qua InternalsVisibleTo.
    /// </summary>
    internal IReadOnlyList<TraceEvent> ActiveSnapshot()
    {
        lock (_gate)
            return new List<TraceEvent>(_active.Values);
    }
}
