using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Keeper.Generations;
using KeeperRequestGrpc = RouterBalancing.Contracts.Keeper.V1.KeeperRequestService;
using CoreProxyEndpoint = RouterBalancing.Core.Engine.ProxyEndpoint;
using CoreRequestPriority = RouterBalancing.Core.Engine.RequestPriority;
using ContractsRequestPriority = RouterBalancing.Contracts.Keeper.V1.RequestPriority;
using ContractsProxyEndpoint = RouterBalancing.Contracts.Keeper.V1.ProxyEndpoint;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Security;
using RouterBalancing.Core.Server;

namespace RouterBalancing.Keeper.Requests;

/// <summary>Đưa public request qua cùng API-key middleware, queue và dispatcher hiện có.</summary>
public sealed class KeeperRequestService(
    IRequestQueue queue,
    IExecutionList executions,
    ProxyRequestHandler handler,
    ILogService log,
    ITraceFeed trace,
    IApiMonitorStore monitor,
    ResponseFinalizationTracker responseTracker,
    KeeperLifecycle lifecycle,
    KeeperPendingRequestRegistry pendingRequests,
    ClientKeyAuthCache authCache,
    IClientKeyRateLimiter rateLimiter,
    IClientKeyService clientKeys,
    IRequestCancelService cancelService,
    IRequestPriorityService priorityService,
    IServiceProvider services) : KeeperRequestGrpc.KeeperRequestServiceBase
{
    private static readonly HashSet<string> PublicHeaderAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "x-api-key", "x-priority", "openai-beta",
    };

    /// <summary>Trả models/requests qua cùng public middleware và endpoint helpers.</summary>
    public override async Task<PublicResourceResponse> GetPublicResource(PublicResourceRequest request,
        ServerCallContext context)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = services,
            RequestAborted = context.CancellationToken,
            Response = { Body = new MemoryStream() },
        };
        foreach (var header in request.PublicHeaders)
        {
            if (PublicHeaderAllowlist.Contains(header.Key)) http.Request.Headers[header.Key] = header.Value;
        }
        var middleware = new ApiKeyMiddleware(_ => Task.CompletedTask, authCache, rateLimiter, clientKeys, log);
        await middleware.InvokeAsync(http);
        if (http.Response.StatusCode == 200)
        {
            if (request.Resource == PublicResource.Models)
                await (await ProxyApp.ModelsAsync(http)).ExecuteAsync(http);
            else if (request.Resource == PublicResource.Requests)
                await ProxyApp.RequestsSnapshot(queue, executions).ExecuteAsync(http);
            else
                http.Response.StatusCode = 400;
        }
        var body = (MemoryStream)http.Response.Body;
        return new PublicResourceResponse
        {
            StatusCode = http.Response.StatusCode,
            ContentType = http.Response.ContentType ?? "application/json",
            Body = ByteString.CopyFrom(body.ToArray()),
        };
    }

    /// <summary>Chạy cùng public API-key/rate-limit middleware trước request control.</summary>
    public override async Task<ControlAuthorizationResponse> AuthorizeControl(
        ControlAuthorizationRequest request, ServerCallContext context)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = services,
            RequestAborted = context.CancellationToken,
            Response = { Body = new MemoryStream() },
        };
        foreach (var header in request.PublicHeaders)
        {
            if (PublicHeaderAllowlist.Contains(header.Key))
                http.Request.Headers[header.Key] = header.Value;
        }
        var middleware = new ApiKeyMiddleware(_ => Task.CompletedTask, authCache, rateLimiter, clientKeys, log);
        await middleware.InvokeAsync(http);
        var body = (MemoryStream)http.Response.Body;
        return new ControlAuthorizationResponse
        {
            StatusCode = http.Response.StatusCode,
            ContentType = http.Response.ContentType ?? "application/json",
            ErrorBody = ByteString.CopyFrom(body.ToArray()),
        };
    }

    /// <summary>Hủy request còn trong queue bằng cùng RequestCancelService của engine.</summary>
    public override Task<CancelResponse> Cancel(CancelRequest request, ServerCallContext context)
    {
        var owned = pendingRequests.Get(request.RequestId);
        if (owned is null)
            return Task.FromResult(new CancelResponse { Result = CancelResponse.Types.Result.NotFound });
        if (owned.GenerationId != request.GenerationId
            || owned.OwnershipRevision != request.OwnershipRevision)
            return Task.FromResult(new CancelResponse { Result = CancelResponse.Types.Result.StaleOwner });
        var result = cancelService.Cancel(request.RequestId);
        return Task.FromResult(new CancelResponse
        {
            Result = result switch
            {
                RequestCancelResult.Cancelled => CancelResponse.Types.Result.Cancelled,
                RequestCancelResult.NotCancellable => CancelResponse.Types.Result.NotCancellable,
                _ => CancelResponse.Types.Result.NotFound,
            },
        });
    }

    /// <summary>Đổi priority request còn trong queue bằng cùng RequestPriorityService.</summary>
    public override Task<SetPriorityResponse> SetPriority(SetPriorityRequest request, ServerCallContext context)
    {
        var owned = pendingRequests.Get(request.RequestId);
        if (owned is null)
            return Task.FromResult(new SetPriorityResponse { Result = SetPriorityResponse.Types.Result.NotFound });
        if (owned.GenerationId != request.GenerationId
            || owned.OwnershipRevision != request.OwnershipRevision)
            return Task.FromResult(new SetPriorityResponse { Result = SetPriorityResponse.Types.Result.StaleOwner });
        var priority = request.Priority switch
        {
            ContractsRequestPriority.Highest => CoreRequestPriority.Highest,
            ContractsRequestPriority.High => CoreRequestPriority.High,
            _ => CoreRequestPriority.Normal,
        };
        var result = priorityService.SetPriority(request.RequestId, priority);
        if (result == RequestPriorityResult.Updated)
            pendingRequests.UpdatePriority(request.RequestId, request.Priority);
        return Task.FromResult(new SetPriorityResponse
        {
            Result = result switch
            {
                RequestPriorityResult.Updated => SetPriorityResponse.Types.Result.Updated,
                RequestPriorityResult.NotUpdatable => SetPriorityResponse.Types.Result.NotUpdatable,
                _ => SetPriorityResponse.Types.Result.NotFound,
            },
        });
    }

    /// <summary>Execute request qua transport-neutral entry point để test không cần ServerCallContext.</summary>
    public override Task Execute(RequestEnvelope request, IServerStreamWriter<ResponseFrame> responseStream,
        ServerCallContext context) => ExecuteAsync(request, responseStream, context.CancellationToken);

    /// <summary>Validate, xác thực và chạy request tới terminal frames.</summary>
    public async Task ExecuteAsync(RequestEnvelope request, IServerStreamWriter<ResponseFrame> responseStream,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        RequestEnvelopeValidator.Validate(request);
        lifecycle.BeginSubmission(request.GenerationId);
        var submissionOpen = true;

        var coreEndpoint = request.Endpoint == ContractsProxyEndpoint.Responses
            ? CoreProxyEndpoint.Responses
            : CoreProxyEndpoint.Chat;
        responseTracker.Increment();
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            RequestAborted = cancellationToken,
        };
        context.Request.Body = new MemoryStream(request.Body.ToArray(), writable: false);
        context.Request.Path = coreEndpoint == CoreProxyEndpoint.Responses
            ? "/v1/responses"
            : "/v1/chat/completions";
        foreach (var header in request.PublicHeaders)
        {
            if (PublicHeaderAllowlist.Contains(header.Key))
                context.Request.Headers[header.Key] = header.Value;
        }
        context.Request.Headers["X-Priority"] = request.Priority switch
        {
            ContractsRequestPriority.Highest => "max",
            ContractsRequestPriority.High => "high",
            _ => "normal",
        };
        context.Items[ClientKeyItems.RequestId] = request.RequestId;

        var frameBody = new FrameResponseBody(request, responseStream, context);
        context.Response.Body = frameBody;

        var next = new RequestDelegate(async _ =>
        {
            await ProxyApp.RunQueueFirstAsync(context, queue, executions, handler, log, trace, monitor,
                ProxyProtocols.For(coreEndpoint), coreEndpoint,
                async accepted =>
                {
                    pendingRequests.Register(request);
                    await frameBody.WriteAcceptedAsync(accepted);
                    lifecycle.EndSubmission();
                    submissionOpen = false;
                },
                queued => queued.AdmissionOrder = request.AdmissionOrder);
        });
        try
        {
            var middleware = new ApiKeyMiddleware(next, authCache, rateLimiter, clientKeys, log);
            await middleware.InvokeAsync(context);
            var withdrawn = pendingRequests.ConsumeWithdrawal(request.RequestId);
            await frameBody.CompleteAsync(cancellationToken.IsCancellationRequested,
                withdrawn ? "withdrawn" : string.Empty);
        }
        finally
        {
            pendingRequests.Remove(request.RequestId);
            responseTracker.Decrement();
            if (submissionOpen) lifecycle.EndSubmission();
        }
    }
}

/// <summary>Chuyển response stream của engine thành versioned response frames.</summary>
internal sealed class FrameResponseBody : Stream
{
    private static readonly byte[] KeepAlive = ": keep-alive\n\n"u8.ToArray();
    private readonly RequestEnvelope _request;
    private readonly IServerStreamWriter<ResponseFrame> _writer;
    private readonly DefaultHttpContext _context;
    private ulong _sequence;
    private bool _responseStarted;
    private long _contentBytes;

    internal FrameResponseBody(RequestEnvelope request, IServerStreamWriter<ResponseFrame> writer,
        DefaultHttpContext context)
    {
        _request = request;
        _writer = writer;
        _context = context;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => 0;
    public override long Position { get; set; }

    internal async Task WriteAcceptedAsync(ProxyRequestAccepted accepted)
    {
        await WriteFrameAsync(new ResponseFrame
        {
            Accepted = new Accepted
            {
                IsStream = accepted.IsStream,
                Model = accepted.Model,
                ClientKeyId = accepted.ClientKeyId?.ToString() ?? string.Empty,
            },
        });
    }

    internal async Task CompleteAsync(bool cancelled, string failureKind = "")
    {
        if (failureKind != "withdrawn" || _responseStarted)
            await EnsureResponseStartedAsync();
        await WriteFrameAsync(new ResponseFrame
        {
            Terminal = new Terminal
            {
                Kind = cancelled ? TerminalKind.Cancelled
                    : _context.Response.StatusCode >= 400 ? TerminalKind.Failed
                    : TerminalKind.Completed,
                Status = _context.Response.StatusCode,
                ContentType = _context.Response.ContentType ?? string.Empty,
                ErrorBody = _context.Response.StatusCode >= 400 && _contentBytes == 0
                    ? ByteString.CopyFromUtf8("{\"error\":{\"message\":\"Request failed\",\"type\":\"server_error\"}}")
                    : ByteString.Empty,
                FailureKind = failureKind,
            },
        });
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count,
        CancellationToken cancellationToken)
    {
        await WriteAsync(new ReadOnlyMemory<byte>(buffer, offset, count), cancellationToken);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        if (buffer.Span.SequenceEqual(KeepAlive))
            return; // Socket Owner tạo public keep-alive độc lập với Keeper lifetime.

        await EnsureResponseStartedAsync();
        if (buffer.Length > 0)
        {
            _contentBytes += buffer.Length;
            await WriteFrameAsync(new ResponseFrame
            {
                BodyChunk = new BodyChunk { Data = ByteString.CopyFrom(buffer.Span) },
            });
        }
    }

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override void WriteByte(byte value) => Write([value], 0, 1);

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) { }

    private async Task EnsureResponseStartedAsync()
    {
        if (_responseStarted) return;
        _responseStarted = true;
        await WriteFrameAsync(new ResponseFrame
        {
            ResponseStarted = new ResponseStarted
            {
                Status = _context.Response.StatusCode,
                ContentType = _context.Response.ContentType ?? string.Empty,
                Headers =
                {
                    ["cache-control"] = _context.Response.Headers.CacheControl.ToString(),
                    ["x-accel-buffering"] = _context.Response.Headers["X-Accel-Buffering"].ToString(),
                    ["retry-after"] = _context.Response.Headers.RetryAfter.ToString(),
                },
            },
        });
    }

    private Task WriteFrameAsync(ResponseFrame frame)
    {
        frame.RequestId = _request.RequestId;
        frame.GenerationId = _request.GenerationId;
        frame.OwnershipRevision = _request.OwnershipRevision;
        frame.InternalAttempt = _request.InternalAttempt;
        frame.Sequence = _sequence++;
        return _writer.WriteAsync(frame);
    }
}
