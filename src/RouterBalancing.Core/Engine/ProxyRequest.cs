using Microsoft.AspNetCore.Http;

namespace RouterBalancing.Core.Engine;

/// <summary>Đại diện 1 request đang nằm trong <see cref="IRequestQueue"/> (spec §2.1).</summary>
public sealed class ProxyRequest
{
    /// <summary>Tạo request từ legacy HttpContext bằng adapter tương thích.</summary>
    public ProxyRequest(string id, RequestPriority priority, string model, byte[] body,
        HttpContext context, ProxyEndpoint endpoint = ProxyEndpoint.Chat)
        : this(id, priority, model, body, new HttpProxyRequestContext(context), endpoint)
    {
    }

    /// <summary>Tạo request từ transport-neutral context.</summary>
    public ProxyRequest(string id, RequestPriority priority, string model, byte[] body,
        IProxyRequestContext context, ProxyEndpoint endpoint = ProxyEndpoint.Chat)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(context);

        Id = id;
        Priority = priority;
        Model = model;
        Body = body;
        Context = context;
        Endpoint = endpoint;
    }

    /// <summary>Mã request (8 ký tự base36).</summary>
    public string Id { get; }

    /// <summary>Mức ưu tiên hiện tại — đổi được demote 1-Highest hoặc SetPriority.</summary>
    public RequestPriority Priority { get; internal set; }

    /// <summary>Tên model/combo gốc.</summary>
    public string Model { get; }

    /// <summary>Body đã buffer.</summary>
    public byte[] Body { get; }

    /// <summary>Request/response context độc lập transport.</summary>
    public IProxyRequestContext Context { get; }

    /// <summary>Đích protocol — dispatcher resolve <see cref="ProxyProtocols.For"/> theo giá trị này.</summary>
    public ProxyEndpoint Endpoint { get; }

    /// <summary>Admission order do Socket Owner cấp; 0 với request không đi qua Owner.</summary>
    public ulong AdmissionOrder { get; set; }

    /// <summary>Sequence tăng dần toàn cục — key thứ 2 trong bucket (FIFO theo mức).</summary>
    public long Sequence { get; internal set; }

    /// <summary>Thờii điểm vào queue — do <see cref="IRequestQueue.Enqueue"/> gán.</summary>
    public DateTimeOffset EnqueuedAt { get; internal set; } = DateTimeOffset.UtcNow;

    /// <summary>Chỗ dispatcher báo outcome cho endpoint đang await — không dùng khi còn trong queue.</summary>
    public TaskCompletionSource<DispatchOutcome> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Cặp (provider, model) đã thử + lỗi retryable gần nhất — sống qua park/capacity corner re-enqueue.</summary>
    public RetryState Retry { get; } = new();

    /// <summary>Đã từng dispatch hay chưa; không reset khi request park/requeue.</summary>
    public bool EverDispatched { get; private set; }

    /// <summary>Đánh dấu first dispatch commit trước upstream side effect.</summary>
    public void MarkDispatched() => EverDispatched = true;

    /// <summary>Ghi nhận request quay lại queue mà không reset dispatch history.</summary>
    public void MarkParked()
    {
        // Cố ý không reset EverDispatched: queue-resident không đồng nghĩa chưa từng dispatch.
    }
}
