using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace RouterBalancing.Core.Engine;

/// <summary>Adapter giữ nguyên hành vi HttpContext cho legacy host và regression tests.</summary>
public sealed class HttpProxyRequestContext : IProxyRequestContext
{
    private readonly HttpContext _context;

    /// <summary>Bao HttpContext thật và response tương ứng.</summary>
    public HttpProxyRequestContext(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        Response = new HttpProxyResponseContext(context.Response);
    }

    /// <inheritdoc/>
    public CancellationToken RequestAborted
    {
        get => _context.RequestAborted;
        set => _context.RequestAborted = value;
    }

    /// <inheritdoc/>
    public Stream RequestBody => _context.Request.Body;

    /// <inheritdoc/>
    public IDictionary<object, object?> Items => _context.Items;

    /// <inheritdoc/>
    public IFeatureCollection Features => _context.Features;

    /// <inheritdoc/>
    public IProxyResponseContext Response { get; }

    private sealed class HttpProxyResponseContext(HttpResponse response) : IProxyResponseContext
    {
        public bool HasStarted => response.HasStarted;

        public int StatusCode
        {
            get => response.StatusCode;
            set => response.StatusCode = value;
        }

        public string? ContentType
        {
            get => response.ContentType;
            set => response.ContentType = value;
        }

        public Stream Body => response.Body;

        public Task WriteAsync(string payload, CancellationToken cancellationToken) =>
            response.WriteAsync(payload, cancellationToken);
    }
}
