using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace router_balancing_test.Update;

/// <summary>HTTP provider giả có thật socket, đếm mọi request và trả JSON hoặc SSE theo request.</summary>
internal sealed class FakeLlmProvider : IAsyncDisposable
{
    private readonly List<FakeProviderRequest> _requests = [];
    private readonly object _gate = new();
    private WebApplication? _app;
    private ManualResetEventSlim? _responseGate;

    public FakeLlmProvider(string responseMarker = "GENERATIONAL_REQUEST_OK", bool useSse = true)
    {
        ResponseMarker = responseMarker;
        UseSse = useSse;
    }

    public string ResponseMarker { get; }
    public bool UseSse { get; }
    public Uri BaseAddress => _app?.Urls.Single() is { } url ? new Uri(url) : throw new InvalidOperationException("Provider is not started.");

    public async Task StartAsync()
    {
        if (_app is not null) return;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();
        _app.Run(async context =>
        {
            var body = await new StreamReader(context.Request.Body, Encoding.UTF8)
                .ReadToEndAsync(context.RequestAborted);
            lock (_gate)
                _requests.Add(new FakeProviderRequest(context.Request.Method, context.Request.Path.ToString(),
                    context.Request.Headers.Authorization.ToString(), body));
            if (!HttpMethods.IsPost(context.Request.Method) || context.Request.Path != "/v1/chat/completions")
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (_responseGate is { } responseGate)
                await Task.Run(() => responseGate.Wait(context.RequestAborted), context.RequestAborted);
            if (UseSse && HasStreamTrue(body))
            {
                await WriteSseAsync(context);
                return;
            }
            await context.Response.WriteAsJsonAsync(new
            {
                id = "chatcmpl-fake-provider",
                @object = "chat.completion",
                created = 0,
                model = "fake-model",
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        message = new { role = "assistant", content = ResponseMarker },
                        finish_reason = "stop",
                    },
                },
                usage = new { prompt_tokens = 4, completion_tokens = 1, total_tokens = 5 },
            }, context.RequestAborted);
        });
        await _app.StartAsync();
    }

    public IReadOnlyList<FakeProviderRequest> SnapshotRequests()
    {
        lock (_gate) return _requests.ToArray();
    }

    public async Task<IReadOnlyList<FakeProviderRequest>> WaitForRequestCountAsync(int expected,
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        while (true)
        {
            if (SnapshotRequests().Count >= expected) return SnapshotRequests();
            await Task.Delay(25, timeoutSource.Token);
        }
    }

    private bool HasStreamTrue(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("stream", out var stream)
                && stream.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task WriteSseAsync(HttpContext context)
    {
        context.Response.ContentType = "text/event-stream";
        var payloads = new[]
        {
            JsonSerializer.Serialize(new
            {
                id = "chatcmpl-fake-provider",
                @object = "chat.completion.chunk",
                created = 0,
                model = "fake-model",
                choices = new[] { new { index = 0, delta = new { role = "assistant", content = "" }, finish_reason = (string?)null } },
                usage = new { prompt_tokens = 4, completion_tokens = 1, total_tokens = 5 },
            }),
            JsonSerializer.Serialize(new
            {
                id = "chatcmpl-fake-provider",
                @object = "chat.completion.chunk",
                created = 0,
                model = "fake-model",
                choices = new[] { new { index = 0, delta = new { content = ResponseMarker }, finish_reason = (string?)null } },
                usage = new { prompt_tokens = 4, completion_tokens = 1, total_tokens = 5 },
            }),
            JsonSerializer.Serialize(new
            {
                id = "chatcmpl-fake-provider",
                @object = "chat.completion.chunk",
                created = 0,
                model = "fake-model",
                choices = new[] { new { index = 0, delta = new { }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 4, completion_tokens = 1, total_tokens = 5 },
            }),
        };
        foreach (var payload in payloads)
        {
            await context.Response.WriteAsync($"data: {payload}\n\n", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
        }
        await context.Response.WriteAsync("data: [DONE]\n\n", context.RequestAborted);
    }

    /// <summary>Giữ response sau khi request đã tới provider để tạo in-flight update window thật.</summary>
    public void HoldResponses() => _responseGate = new ManualResetEventSlim(false);

    /// <summary>Nhả mọi response đang giữ để drain hoàn tất.</summary>
    public void ReleaseResponses() => _responseGate?.Set();

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        _responseGate?.Dispose();
    }
}

internal sealed record FakeProviderRequest(string Method, string Path, string Authorization, string Body);
