using Microsoft.AspNetCore.Http;
using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.SocketOwner.PublicHttp;

/// <summary>Trạng thái response public của một request.</summary>
public sealed class PublicResponseState
{
    /// <summary>Response đã commit headers hay chưa.</summary>
    public bool Started { get; set; }

    /// <summary>Request có phải streaming hay không.</summary>
    public bool IsStream { get; set; }

    /// <summary>Đã nhận terminal outcome hay chưa.</summary>
    public bool Terminal { get; set; }

    /// <summary>Số content bytes, không tính keepalive.</summary>
    public long ContentBytes { get; set; }

    /// <summary>Có thể chèn SSE comment tại vị trí này mà không phá data frame.</summary>
    public bool AtLineStart { get; set; } = true;

    /// <summary>Sequence cuối đã áp dụng.</summary>
    public ulong LastSequence { get; set; }
}

/// <summary>Map Accepted và ResponseFrame sang public HttpContext.</summary>
public static class PublicResponseMapper
{
    private static readonly byte[] KeepAlive = ": keep-alive\n\n"u8.ToArray();

    /// <summary>Commit early 200 + SSE chỉ cho streaming sau khi Keeper đã accept.</summary>
    public static async Task AcceptAsync(HttpContext context, Accepted accepted, PublicResponseState state)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(accepted);
        ArgumentNullException.ThrowIfNull(state);
        if (!accepted.IsStream) return;
        if (state.Started)
        {
            state.IsStream = true;
            return; // Controlled rollback nhận Accepted lần nữa trên cùng public response.
        }

        state.IsStream = true;
        context.Response.StatusCode = 200;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache, no-transform";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        await context.Response.StartAsync(context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
        state.Started = true;
    }

    /// <summary>Ghi response frame theo sequence, không overwrite early SSE headers.</summary>
    public static async Task WriteFrameAsync(HttpContext context, ResponseFrame frame, PublicResponseState state)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(state);
        if (frame.Sequence != 0 && frame.Sequence <= state.LastSequence)
            throw new InvalidOperationException("Response frame sequence is stale or duplicated.");

        switch (frame.PayloadCase)
        {
            case ResponseFrame.PayloadOneofCase.ResponseStarted:
                if (!state.Started)
                {
                    context.Response.StatusCode = frame.ResponseStarted.Status;
                    context.Response.ContentType = frame.ResponseStarted.ContentType;
                    foreach (var header in frame.ResponseStarted.Headers)
                        context.Response.Headers[header.Key] = header.Value;
                    state.Started = true;
                }
                break;

            case ResponseFrame.PayloadOneofCase.BodyChunk:
                if (!state.Started)
                {
                    await context.Response.StartAsync(context.RequestAborted);
                    state.Started = true;
                }
                var bytes = frame.BodyChunk.Data.ToByteArray();
                await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
                state.ContentBytes += bytes.Length;
                state.AtLineStart = bytes.Length == 0 || bytes[^1] == (byte)'\n';
                break;

            case ResponseFrame.PayloadOneofCase.Terminal:
                if (!state.Started)
                {
                    context.Response.StatusCode = frame.Terminal.Status;
                    context.Response.ContentType = frame.Terminal.ContentType;
                    state.Started = true;
                }
                if (frame.Terminal.Status >= 400 && state.ContentBytes == 0
                    && frame.Terminal.ErrorBody.Length > 0)
                {
                    var error = frame.Terminal.ErrorBody.ToByteArray();
                    await context.Response.Body.WriteAsync(error, context.RequestAborted);
                    state.ContentBytes += error.Length;
                    state.AtLineStart = error[^1] == (byte)'\n';
                }
                state.Terminal = true;
                break;
        }

        if (frame.Sequence > 0) state.LastSequence = frame.Sequence;
    }

    /// <summary>Không biến EOF/transport failure thành response thành công rỗng.</summary>
    public static async Task TransportFailureAsync(HttpContext context, PublicResponseState state)
    {
        if (state.Terminal) return;
        var payload = state.IsStream
            ? "data: {\"error\":{\"message\":\"Upstream response ended unexpectedly\",\"type\":\"server_error\"}}\n\n"u8.ToArray()
            : "{\"error\":{\"message\":\"Upstream response ended unexpectedly\",\"type\":\"server_error\"}}"u8.ToArray();
        if (state.AtLineStart) await context.Response.Body.WriteAsync(payload, context.RequestAborted);
        state.Terminal = true;
    }

    /// <summary>Ghi keepalive độc lập với Keeper, chỉ tại line boundary.</summary>
    public static async Task KeepAliveAsync(HttpContext context, PublicResponseState state)
    {
        if (!state.IsStream || state.Terminal || !state.AtLineStart) return;
        await context.Response.Body.WriteAsync(KeepAlive, context.RequestAborted);
    }
}
