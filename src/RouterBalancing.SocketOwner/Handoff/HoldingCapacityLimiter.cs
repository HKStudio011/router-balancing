using Grpc.Core;

namespace RouterBalancing.SocketOwner.Handoff;

/// <summary>Snapshot capacity không chứa body hoặc secret.</summary>
public readonly record struct HoldingCapacitySnapshot(int RequestCount, long BufferedBytes);

/// <summary>Giới hạn request và public body được Owner giữ cho một generation Holding.</summary>
public sealed class HoldingCapacityLimiter
{
    /// <summary>Số request tối đa được nhận trong Holding.</summary>
    public const int MaxRequests = 256;

    /// <summary>Tổng public body tối đa trong Holding.</summary>
    public const long MaxBufferedBytes = 256L * 1024 * 1024;

    /// <summary>Giới hạn một request/response message trên internal transport.</summary>
    public const int MaxMessageBytes = 32 * 1024 * 1024;

    private readonly object _sync = new();
    private readonly int _maxRequests;
    private readonly long _maxBufferedBytes;
    private int _requestCount;
    private long _bufferedBytes;

    /// <summary>Tạo limiter với production defaults hoặc giới hạn nhỏ hơn cho fault-injection tests.</summary>
    public HoldingCapacityLimiter(int maxRequests = MaxRequests, long maxBufferedBytes = MaxBufferedBytes)
    {
        if (maxRequests <= 0) throw new ArgumentOutOfRangeException(nameof(maxRequests));
        if (maxBufferedBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBufferedBytes));
        _maxRequests = maxRequests;
        _maxBufferedBytes = maxBufferedBytes;
    }

    /// <summary>Số request Holding hiện tại.</summary>
    public int RequestCount
    {
        get { lock (_sync) return _requestCount; }
    }

    /// <summary>Số byte public body hiện được giữ trong Holding.</summary>
    public long BufferedBytes
    {
        get { lock (_sync) return _bufferedBytes; }
    }

    /// <summary>Reserve capacity nguyên tử trước khi request được chấp nhận.</summary>
    public void TryAcquire(long bodyBytes)
    {
        if (bodyBytes < 0 || bodyBytes > MaxMessageBytes)
            throw new RpcException(new Status(StatusCode.ResourceExhausted, "Request body exceeds the internal message limit."));

        lock (_sync)
        {
            if (_requestCount >= _maxRequests)
                throw new RpcException(new Status(StatusCode.ResourceExhausted, "Holding request capacity is exhausted."));
            if (bodyBytes > _maxBufferedBytes - _bufferedBytes)
                throw new RpcException(new Status(StatusCode.ResourceExhausted, "Holding body capacity is exhausted."));

            _requestCount++;
            _bufferedBytes += bodyBytes;
        }
    }

    /// <summary>Trả capacity sau terminal outcome hoặc controlled withdrawal.</summary>
    public void Release(long bodyBytes)
    {
        if (bodyBytes < 0) throw new ArgumentOutOfRangeException(nameof(bodyBytes));
        lock (_sync)
        {
            if (_requestCount == 0 || bodyBytes > _bufferedBytes)
                throw new InvalidOperationException("Holding capacity release exceeds the acquired capacity.");

            _requestCount--;
            _bufferedBytes -= bodyBytes;
        }
    }
}
