using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.Keeper.Requests;

/// <summary>Lưu envelope authoritative của request đã accepted để controlled withdrawal không dựng lại dữ liệu.</summary>
public sealed class KeeperPendingRequestRegistry
{
    private readonly object _sync = new();
    private readonly Dictionary<string, RequestEnvelope> _requests = new(StringComparer.Ordinal);
    private readonly HashSet<string> _withdrawn = new(StringComparer.Ordinal);

    /// <summary>Lưu bản clone sau khi queue đã accept request.</summary>
    public void Register(RequestEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        lock (_sync)
        {
            if (!_requests.TryAdd(envelope.RequestId, envelope.Clone()))
                throw new InvalidOperationException("The Keeper request ID is already registered.");
        }
    }

    /// <summary>Đọc bản clone của envelope hiện tại.</summary>
    public RequestEnvelope? Get(string requestId)
    {
        lock (_sync)
            return _requests.TryGetValue(requestId, out var envelope) ? envelope.Clone() : null;
    }

    /// <summary>Cập nhật priority sẽ được withdrawal mang sang generation kế.</summary>
    public void UpdatePriority(string requestId, RequestPriority priority)
    {
        lock (_sync)
        {
            if (_requests.TryGetValue(requestId, out var envelope))
                envelope.Priority = priority;
        }
    }

    /// <summary>Đánh dấu request đã được rút khỏi queue để terminal không bị map như outcome thật.</summary>
    public void MarkWithdrawn(string requestId)
    {
        lock (_sync) _withdrawn.Add(requestId);
    }

    /// <summary>Kiểm tra và xoá dấu withdrawal sau khi terminal đã được tạo.</summary>
    public bool ConsumeWithdrawal(string requestId)
    {
        lock (_sync) return _withdrawn.Remove(requestId);
    }

    /// <summary>Gỡ envelope sau khi response writer đã finalize.</summary>
    public void Remove(string requestId)
    {
        lock (_sync)
        {
            _requests.Remove(requestId);
            _withdrawn.Remove(requestId);
        }
    }
}
