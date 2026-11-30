using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.SocketOwner.Requests;

/// <summary>Registry authoritative cho ownership của mọi public request đang sống.</summary>
public sealed class ClientExchangeRegistry
{
    private readonly object _sync = new();
    private readonly Dictionary<string, ClientExchange> _exchanges = new(StringComparer.Ordinal);

    /// <summary>Đăng ký request identity duy nhất.</summary>
    public void Register(ClientExchange exchange)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        lock (_sync)
        {
            if (!_exchanges.TryAdd(exchange.RequestId, exchange))
                throw new InvalidOperationException("The request ID is already registered.");
        }
    }

    /// <summary>Đọc exchange theo request ID.</summary>
    public ClientExchange Get(string requestId)
    {
        ArgumentException.ThrowIfNullOrEmpty(requestId);
        lock (_sync)
            return _exchanges.TryGetValue(requestId, out var exchange)
                ? exchange
                : throw new KeyNotFoundException("The request is not registered.");
    }

    /// <summary>Gỡ đúng instance sau terminal outcome để entry/body không bị giữ vô hạn.</summary>
    internal void Remove(ClientExchange exchange)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        lock (_sync)
        {
            if (_exchanges.TryGetValue(exchange.RequestId, out var current)
                && ReferenceEquals(current, exchange))
            {
                _exchanges.Remove(exchange.RequestId);
            }
        }
    }

    /// <summary>
    /// Validate toàn bộ withdrawal trước khi đổi ownership để lỗi ở một request không tạo partial replay.
    /// </summary>
    internal bool TryReassignPendingBatch(IReadOnlyList<RequestEnvelope> requests,
        Guid sourceGenerationId, Guid targetGenerationId)
    {
        ArgumentNullException.ThrowIfNull(requests);
        lock (_sync)
        {
            var identities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var request in requests)
            {
                if (request is null || !identities.Add(request.RequestId)
                    || !_exchanges.TryGetValue(request.RequestId, out var exchange)
                    || exchange.GenerationId != sourceGenerationId
                    || exchange.OwnershipRevision != request.OwnershipRevision
                    || exchange.InternalAttempt != request.InternalAttempt
                    || exchange.State != ClientExchangeState.Pending
                    || exchange.EverDispatched
                    || request.EverDispatched
                    || !Guid.TryParse(request.GenerationId, out var envelopeGenerationId)
                    || envelopeGenerationId != sourceGenerationId)
                {
                    return false;
                }
            }

            foreach (var request in requests)
            {
                var exchange = _exchanges[request.RequestId];
                exchange.UpdatePriority(request.Priority);
                exchange.BeginReassign(targetGenerationId);
                exchange.StartInternalAttempt();
            }
            return true;
        }
    }
}
