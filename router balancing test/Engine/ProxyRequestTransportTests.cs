using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using RouterBalancing.Core.Engine;

namespace router_balancing_test.Engine;

/// <summary>Kiểm tra engine tách khỏi public HttpContext và giữ first-dispatch history.</summary>
public sealed class ProxyRequestTransportTests
{
    [Fact]
    public async Task WriteErrorAsync_WithTransportContext_WritesWithoutHttpContext()
    {
        var context = new StubRequestContext();

        await ProxyRequestHandler.WriteErrorAsync(context, 400, "bad request",
            "invalid_request_error", null, null);

        Assert.Equal(400, context.Response.StatusCode);
        Assert.Equal("application/json", context.Response.ContentType);
        Assert.Contains("bad request", Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
        Assert.True(context.Response.HasStarted);
    }

    [Fact]
    public void HttpContextAdapter_PreservesItemsAbortAndBody()
    {
        var http = new DefaultHttpContext();
        var token = new CancellationTokenSource().Token;
        http.RequestAborted = token;
        http.Items["key"] = "value";
        http.Response.Body = new MemoryStream();

        IProxyRequestContext context = new HttpProxyRequestContext(http);

        Assert.Equal(token, context.RequestAborted);
        Assert.Equal("value", context.Items["key"]);
        Assert.Same(http.Response.Body, context.Response.Body);
    }

    [Fact]
    public void EverDispatched_RemainsTrueAfterPark()
    {
        var request = new ProxyRequest("req-1", RequestPriority.Normal, "model", [1],
            new DefaultHttpContext());

        request.MarkDispatched();
        request.MarkParked();

        Assert.True(request.EverDispatched);
    }
}

internal sealed class StubRequestContext : IProxyRequestContext
{
    public CancellationToken RequestAborted { get; set; }
    public Stream RequestBody { get; } = new MemoryStream();
    public IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
    public IFeatureCollection Features { get; } = new FeatureCollection();
    public IProxyResponseContext Response { get; } = new StubResponseContext();
}

internal sealed class StubResponseContext : IProxyResponseContext
{
    public bool HasStarted { get; private set; }
    public int StatusCode { get; set; } = 200;
    public string? ContentType { get; set; }
    public Stream Body { get; } = new MemoryStream();

    public async Task WriteAsync(string payload, CancellationToken cancellationToken)
    {
        HasStarted = true;
        await Body.WriteAsync(Encoding.UTF8.GetBytes(payload), cancellationToken);
    }
}
