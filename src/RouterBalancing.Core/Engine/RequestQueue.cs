using System.Diagnostics.CodeAnalysis;

namespace RouterBalancing.Core.Engine;

/// <summary>
/// 3 bucket <see cref="SortedList{TKey,TValue}"/> theo mức ưu tiên, key = Sequence tăng dần
/// (FIFO trong cùng mức); dictionary id để tra nhanh. Mọi mutate dưới 1 lock —
/// Enqueue/TryRemove/SetPriority atomic với nhau (race cancel-vs-Take: ai lấy được lock sau thắng).
/// </summary>
public sealed class RequestQueue : IRequestQueue
{
    private readonly object _lock = new();
    private readonly SortedList<long, ProxyRequest> _highest = [];
    private readonly SortedList<long, ProxyRequest> _high = [];
    private readonly SortedList<long, ProxyRequest> _normal = [];
    private readonly Dictionary<string, ProxyRequest> _byId = new();
    private long _sequence;

    private readonly ITraceFeed? _trace;

    /// <summary>
    /// Tạo queue rỗng. <paramref name="trace"/> null (mặc định) → không publish
    /// priority-update — test cũ dùng <c>new RequestQueue()</c> không đổi hành vi.
    /// </summary>
    /// <param name="trace">Feed nhận update Priority khi demote/đổi ưu tiên (spec G3).</param>
    public RequestQueue(ITraceFeed? trace = null) => _trace = trace;

    /// <inheritdoc/>
    public event Action? Changed;

    /// <inheritdoc/>
    public bool Enqueue(ProxyRequest request)
    {
        List<ProxyRequest> demoted = [];
        lock (_lock)
        {
            if (_byId.ContainsKey(request.Id))
                return false;
            if (request.AdmissionOrder > 0)
            {
                if (request.AdmissionOrder > long.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(request), "Admission order exceeds the queue sequence range.");
                var admissionSequence = (long)request.AdmissionOrder;
                if (_highest.ContainsKey(admissionSequence) || _high.ContainsKey(admissionSequence)
                    || _normal.ContainsKey(admissionSequence))
                    return false;
                request.Sequence = admissionSequence;
                _sequence = Math.Max(_sequence, admissionSequence);
            }
            else
            {
                request.Sequence = ++_sequence;
            }
            request.EnqueuedAt = DateTimeOffset.UtcNow;
            Bucket(request.Priority).Add(request.Sequence, request);
            _byId[request.Id] = request;
            if (request.Priority == RequestPriority.Highest)
                demoted = DemoteOtherHighest(keep: request);
        }
        // Publish + event ngoài lock: subscriber không được chạy khi đang giữ lock queue.
        foreach (var item in demoted)
            PublishPriorityUpdate(item);
        Changed?.Invoke();
        return true;
    }

    /// <inheritdoc/>
    public bool Peek([NotNullWhen(true)] out ProxyRequest? request)
    {
        lock (_lock)
        {
            if (TryPeek(_highest, out request) || TryPeek(_high, out request) || TryPeek(_normal, out request))
                return true;
            request = null;
            return false;
        }
    }

    /// <inheritdoc/>
    public bool Take(string id, [NotNullWhen(true)] out ProxyRequest? request) =>
        Remove(id, fireChanged: false, out request);

    /// <inheritdoc/>
    public bool TryRemove(string id, [NotNullWhen(true)] out ProxyRequest? request) =>
        Remove(id, fireChanged: true, out request);

    /// <inheritdoc/>
    public bool TryRemoveBatch(IReadOnlyList<string> ids, out IReadOnlyList<ProxyRequest> removed)
    {
        lock (_lock)
        {
            var candidates = new List<ProxyRequest>(ids.Count);
            var unique = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                if (!unique.Add(id) || !_byId.TryGetValue(id, out var candidate))
                {
                    removed = [];
                    return false;
                }
                candidates.Add(candidate);
            }
            foreach (var candidate in candidates)
            {
                _byId.Remove(candidate.Id);
                Bucket(candidate.Priority).Remove(candidate.Sequence);
            }
            removed = candidates;
        }
        if (ids.Count > 0) Changed?.Invoke();
        return true;
    }

    private bool Remove(string id, bool fireChanged, [NotNullWhen(true)] out ProxyRequest? request)
    {
        lock (_lock)
        {
            if (!_byId.TryGetValue(id, out var removed))
            {
                request = null;
                return false;
            }
            _byId.Remove(id);
            Bucket(removed.Priority).Remove(removed.Sequence);
            request = removed;
        }
        if (fireChanged)
            Changed?.Invoke();
        return true;
    }

    /// <inheritdoc/>
    public bool SetPriority(string id, RequestPriority priority)
    {
        ProxyRequest? changed = null;
        List<ProxyRequest> demoted = [];
        lock (_lock)
        {
            if (!_byId.TryGetValue(id, out var request))
                return false;
            if (request.Priority == priority)
                return true;
            Bucket(request.Priority).Remove(request.Sequence);
            request.Priority = priority;
            Bucket(priority).Add(request.Sequence, request);
            changed = request;
            // Thăng cấp lên Highest → hạ cấp các Highest khác (luật 1-Highest có hiệu lực cả ở đây)
            if (priority == RequestPriority.Highest)
                demoted = DemoteOtherHighest(keep: request);
        }
        // Publish + event ngoài lock: subscriber không được chạy khi đang giữ lock queue.
        if (changed is not null)
            PublishPriorityUpdate(changed);
        foreach (var item in demoted)
            PublishPriorityUpdate(item);
        Changed?.Invoke();
        return true;
    }

    /// <inheritdoc/>
    public bool Contains(string id)
    {
        lock (_lock)
            return _byId.ContainsKey(id);
    }

    /// <inheritdoc/>
    public IReadOnlyList<ProxyRequest> Snapshot()
    {
        lock (_lock)
        {
            List<ProxyRequest> all = [.. _highest.Values, .. _high.Values, .. _normal.Values];
            return all;
        }
    }

    /// <summary>
    /// Hạ tất cả request Highest (trừ <paramref name="keep"/>) xuống High — luật 1-Highest.
    /// </summary>
    /// <param name="keep">Request Highest mới được giữ nguyên.</param>
    /// <returns>Các request bị hạ, dùng để publish priority-update sau khi thoát lock.</returns>
    private List<ProxyRequest> DemoteOtherHighest(ProxyRequest keep)
    {
        // Copy key trước khi sửa — không sửa SortedList khi đang enumerate
        var demote = _highest.Keys.Where(k => k != keep.Sequence).ToList();
        List<ProxyRequest> demoted = [];
        foreach (var key in demote)
        {
            var item = _highest[key];
            _highest.Remove(key);
            item.Priority = RequestPriority.High;
            _high.Add(key, item);
            demoted.Add(item);
        }
        return demoted;
    }

    // Stage=Received + Priority mới: UI Live Trace upsert badge theo RequestId (spec G3) —
    // chỉ gọi ngoài _lock (xem comment ở Enqueue/SetPriority).
    private void PublishPriorityUpdate(ProxyRequest request) =>
        _trace?.Publish(new TraceEvent(request.Id, TraceStage.Received, request.Model,
            null, null, null, null, null, DateTimeOffset.Now, Priority: request.Priority));

    private SortedList<long, ProxyRequest> Bucket(RequestPriority priority) => priority switch
    {
        RequestPriority.Highest => _highest,
        RequestPriority.High => _high,
        _ => _normal,
    };

    private static bool TryPeek(SortedList<long, ProxyRequest> bucket,
        [NotNullWhen(true)] out ProxyRequest? request)
    {
        if (bucket.Count > 0)
        {
            request = bucket.Values[0];
            return true;
        }
        request = null;
        return false;
    }
}
