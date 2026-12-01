using Microsoft.AspNetCore.Http.Features;

namespace RouterBalancing.Core.Engine;

/// <summary>Response contract tối thiểu mà engine cần, độc lập public transport.</summary>
public interface IProxyResponseContext
{
    /// <summary>Response đã commit headers hay chưa.</summary>
    bool HasStarted { get; }

    /// <summary>HTTP status hoặc status tương đương của outcome.</summary>
    int StatusCode { get; set; }

    /// <summary>Content-Type public.</summary>
    string? ContentType { get; set; }

    /// <summary>Stream ghi response content.</summary>
    Stream Body { get; }

    /// <summary>Ghi text response và mark response đã bắt đầu.</summary>
    Task WriteAsync(string payload, CancellationToken cancellationToken);
}

/// <summary>Request contract tối thiểu để queue/dispatcher/handler không phụ thuộc HttpContext.</summary>
public interface IProxyRequestContext
{
    /// <summary>Token hủy từ client hoặc internal RPC.</summary>
    CancellationToken RequestAborted { get; set; }

    /// <summary>Body stream của request đầu vào.</summary>
    Stream RequestBody { get; }

    /// <summary>Metadata dùng chung của request.</summary>
    IDictionary<object, object?> Items { get; }

    /// <summary>Transport features tương thích với host hiện có.</summary>
    IFeatureCollection Features { get; }

    /// <summary>Response sink của request.</summary>
    IProxyResponseContext Response { get; }
}
