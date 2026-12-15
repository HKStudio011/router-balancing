using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.Requests;

namespace RouterBalancing.SocketOwner.PublicHttp;

/// <summary>Public HTTP endpoints forward vào một Keeper generation.</summary>
public static class PublicRequestEndpoints
{
    private static readonly HashSet<string> PublicHeaderAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "x-api-key", "x-priority", "openai-beta",
    };

    /// <summary>Map chat/responses, health và request controls.</summary>
    public static void Map(WebApplication app, GenerationClientRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(registry);
        var controls = new RequestControlRouter(registry);
        app.MapGet("/health", () => Results.Json(new { status = "ok" }));
        app.MapGet("/v1/models", context => ForwardPublicResourceAsync(context, registry, PublicResource.Models));
        app.MapGet("/v1/requests", context => ForwardPublicResourceAsync(context, registry, PublicResource.Requests));
        app.MapPost("/v1/chat/completions", (HttpContext context) =>
            ForwardAsync(context, registry, ProxyEndpoint.Chat));
        app.MapPost("/v1/responses", (HttpContext context) =>
            ForwardAsync(context, registry, ProxyEndpoint.Responses));
        app.MapPost("/v1/requests/{id}/cancel", async (string id, HttpContext context) =>
        {
            using var admission = await AdmitOrRejectAsync(context, registry);
            if (admission is null) return;
            var authorization = await controls.AuthorizeAsync(id, ReadPublicHeaders(context), context.RequestAborted);
            if (authorization.StatusCode != 200)
            {
                await WriteAuthorizationAsync(context, authorization);
                return;
            }
            var response = await controls.CancelAsync(id, context.RequestAborted);
            switch (response.Result)
            {
                case CancelResponse.Types.Result.Cancelled:
                    await context.Response.WriteAsJsonAsync(new { cancelled = true });
                    break;
                case CancelResponse.Types.Result.NotCancellable:
                    await WriteErrorAsync(context, 409, $"The request '{id}' is not cancellable", "not_cancellable");
                    break;
                default:
                    await WriteErrorAsync(context, 404, $"The request '{id}' does not exist", "request_not_found");
                    break;
            }
        });
        app.MapPost("/v1/requests/{id}/priority", async (string id, PriorityUpdate update, HttpContext context) =>
        {
            using var admission = await AdmitOrRejectAsync(context, registry);
            if (admission is null) return;
            var authorization = await controls.AuthorizeAsync(id, ReadPublicHeaders(context), context.RequestAborted);
            if (authorization.StatusCode != 200)
            {
                await WriteAuthorizationAsync(context, authorization);
                return;
            }
            var priority = ParsePriority(update.Priority);
            var response = await controls.SetPriorityAsync(id, priority, context.RequestAborted);
            switch (response.Result)
            {
                case SetPriorityResponse.Types.Result.Updated:
                    await context.Response.WriteAsJsonAsync(new { updated = true });
                    break;
                case SetPriorityResponse.Types.Result.NotUpdatable:
                    await WriteErrorAsync(context, 409, $"The request '{id}' priority is not updatable", "not_cancellable");
                    break;
                default:
                    await WriteErrorAsync(context, 404, $"The request '{id}' does not exist", "request_not_found");
                    break;
            }
        });
    }

    private static async Task ForwardAsync(HttpContext context, GenerationClientRegistry registry,
        ProxyEndpoint endpoint)
    {
        if (context.Request.ContentLength > RequestEnvelopeValidator.MaxBodyBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413RequestEntityTooLarge;
            return;
        }

        using var bodyBuffer = registry.BeginBodyBuffering();
        if (bodyBuffer is null)
        {
            await WriteErrorAsync(context, 503, "Public request buffering capacity is exhausted.");
            return;
        }
        await using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted);
            if (read == 0) break;
            if (buffer.Length + read > RequestEnvelopeValidator.MaxBodyBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413RequestEntityTooLarge;
                return;
            }
            if (!bodyBuffer.Write(read))
            {
                await WriteErrorAsync(context, 503, "Public request buffering capacity is exhausted.");
                return;
            }
            buffer.Write(chunk, 0, read);
        }

        var state = new PublicResponseState();
        GenerationAdmission? admission = null;
        ClientExchange? exchange = null;
        AsyncServerStreamingCall<ResponseFrame>? call = null;
        try
        {
            admission = registry.Admit(buffer.Length);
            var generation = admission.Generation;
            var requestId = NewRequestId();
            exchange = new ClientExchange(requestId, generation.Id, endpoint, buffer.ToArray(),
                ParsePriority(context.Request.Headers["X-Priority"].ToString()),
                admission.AdmissionOrder, DateTimeOffset.UtcNow);
            exchange.StartInternalAttempt();
            registry.Exchanges.Register(exchange);
            foreach (var header in context.Request.Headers)
            {
                if (PublicHeaderAllowlist.Contains(header.Key))
                    exchange.PublicHeaders[header.Key] = header.Value.ToString();
            }
            var envelope = CreateEnvelope(exchange);
            var attemptGenerationId = envelope.GenerationId;
            var attemptOwnershipRevision = envelope.OwnershipRevision;
            var attemptNumber = envelope.InternalAttempt;

            context.Response.Headers["X-Request-Id"] = requestId;
            context.Response.Headers["X-Connection-Id"] = context.Connection.Id;
            call = generation.Requests.Execute(envelope, cancellationToken: context.RequestAborted);
            Task<bool>? moveNext = null;
            while (!state.Terminal)
            {
                moveNext ??= call.ResponseStream.MoveNext(context.RequestAborted);
                var keepAlive = Task.Delay(5000, context.RequestAborted);
                var winner = await Task.WhenAny(moveNext, keepAlive);
                if (winner == keepAlive)
                {
                    await PublicResponseMapper.KeepAliveAsync(context, state);
                    continue;
                }
                if (!await moveNext)
                {
                    if (!state.Terminal) throw new InvalidOperationException("Terminal response frame is missing.");
                    break;
                }
                moveNext = null;
                var frame = call.ResponseStream.Current;
                if (frame.RequestId != exchange.RequestId || frame.GenerationId != attemptGenerationId
                    || frame.OwnershipRevision != attemptOwnershipRevision
                    || frame.InternalAttempt != attemptNumber)
                    throw new InvalidOperationException("Response frame identity is stale or invalid.");
                if (frame.PayloadCase == ResponseFrame.PayloadOneofCase.Terminal
                    && frame.Terminal.FailureKind == "withdrawn")
                {
                    await exchange.WaitForReassignmentAsync(frame.OwnershipRevision,
                        context.RequestAborted);
                    if (exchange.GenerationId == generation.Id
                        && exchange.OwnershipRevision == frame.OwnershipRevision)
                        throw new InvalidOperationException("Withdrawal could not be reassigned safely.");
                    // Withdrawn đã được consume nên attempt cũ không còn được dùng nữa;
                    // dispose trước khi thay reference bằng replacement để không rò HTTP/2 resources.
                    call.Dispose();
                    generation = registry.Get(exchange.GenerationId);
                    envelope = CreateEnvelope(exchange);
                    attemptGenerationId = envelope.GenerationId;
                    attemptOwnershipRevision = envelope.OwnershipRevision;
                    attemptNumber = envelope.InternalAttempt;
                    call = generation.Requests.Execute(envelope,
                        cancellationToken: context.RequestAborted);
                    moveNext = null;
                    state.LastSequence = 0;
                    continue;
                }
                if (frame.PayloadCase == ResponseFrame.PayloadOneofCase.Accepted)
                {
                    admission.MarkSubmissionCompleted();
                    exchange.Accept(frame.Accepted.IsStream);
                    await PublicResponseMapper.AcceptAsync(context, frame.Accepted, state);
                }
                else
                {
                    if (frame.PayloadCase == ResponseFrame.PayloadOneofCase.ResponseStarted)
                        exchange.MarkResponseStarted();
                    await PublicResponseMapper.WriteFrameAsync(context, frame, state);
                }
            }
        }
        catch (RpcException ex)
        {
            if (!state.Started)
                await WriteErrorAsync(context, MapStatus(ex.StatusCode), ex.Status.Detail);
            else
                await PublicResponseMapper.TransportFailureAsync(context, state);
        }
        catch (InvalidOperationException ex)
        {
            if (!state.Started)
                await WriteErrorAsync(context, 502, ex.Message);
            else
                await PublicResponseMapper.TransportFailureAsync(context, state);
        }
        finally
        {
            call?.Dispose();
            if (exchange is not null) registry.Exchanges.Remove(exchange);
            admission?.Dispose();
        }
    }

    private static async Task ForwardPublicResourceAsync(HttpContext context,
        GenerationClientRegistry registry, PublicResource resource)
    {
        using var admission = await AdmitOrRejectAsync(context, registry);
        if (admission is null) return;
        if (resource == PublicResource.Models)
        {
            var generation = admission.Generation;
            var request = new PublicResourceRequest
            {
                GenerationId = generation.Id.ToString(),
                Resource = resource,
            };
            foreach (var header in ReadPublicHeaders(context)) request.PublicHeaders.Add(header.Key, header.Value);
            var response = await generation.Requests.GetPublicResourceAsync(request,
                cancellationToken: context.RequestAborted);
            await WriteAuthorizationAsync(context, new ControlAuthorizationResponse
            {
                StatusCode = response.StatusCode,
                ContentType = response.ContentType,
                ErrorBody = response.Body,
            });
            return;
        }

        var items = new List<System.Text.Json.JsonElement>();
        foreach (var generation in registry.Snapshot())
        {
            var request = new PublicResourceRequest
            {
                GenerationId = generation.Id.ToString(),
                Resource = resource,
            };
            foreach (var header in ReadPublicHeaders(context)) request.PublicHeaders.Add(header.Key, header.Value);
            var response = await generation.Requests.GetPublicResourceAsync(request,
                cancellationToken: context.RequestAborted);
            if (response.StatusCode != 200)
            {
                await WriteAuthorizationAsync(context, new ControlAuthorizationResponse
                {
                    StatusCode = response.StatusCode,
                    ContentType = response.ContentType,
                    ErrorBody = response.Body,
                });
                return;
            }
            using var document = JsonDocument.Parse(response.Body.ToByteArray());
            if (document.RootElement.TryGetProperty("requests", out var requests))
                items.AddRange(requests.EnumerateArray().Select(item => item.Clone()));
        }
        await context.Response.WriteAsJsonAsync(new { requests = items }, context.RequestAborted);
    }

    private static async Task<GenerationAdmission?> AdmitOrRejectAsync(HttpContext context,
        GenerationClientRegistry registry)
    {
        try
        {
            return registry.Admit(0);
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.Unavailable or StatusCode.ResourceExhausted)
        {
            await WriteErrorAsync(context, 503, ex.Status.Detail);
            return null;
        }
    }

    private static IReadOnlyDictionary<string, string> ReadPublicHeaders(HttpContext context)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in context.Request.Headers)
        {
            if (PublicHeaderAllowlist.Contains(header.Key)) result[header.Key] = header.Value.ToString();
        }
        return result;
    }

    private static async Task WriteAuthorizationAsync(HttpContext context, ControlAuthorizationResponse authorization)
    {
        context.Response.StatusCode = authorization.StatusCode;
        context.Response.ContentType = authorization.ContentType;
        if (authorization.ErrorBody.Length > 0)
            await context.Response.Body.WriteAsync(authorization.ErrorBody.ToByteArray(), context.RequestAborted);
    }

    private static RequestEnvelope CreateEnvelope(ClientExchange exchange)
    {
        var envelope = new RequestEnvelope
        {
            ProtocolMajor = 1,
            RequestId = exchange.RequestId,
            GenerationId = exchange.GenerationId.ToString(),
            OwnershipRevision = exchange.OwnershipRevision,
            InternalAttempt = exchange.InternalAttempt,
            Endpoint = exchange.Endpoint,
            Body = ByteString.CopyFrom(exchange.Body),
            Priority = exchange.Priority,
            AdmissionOrder = exchange.AdmissionOrder,
            EverDispatched = exchange.EverDispatched,
        };
        foreach (var header in exchange.PublicHeaders)
            envelope.PublicHeaders.Add(header.Key, header.Value);
        return envelope;
    }

    private static int MapStatus(StatusCode status) => status switch
    {
        StatusCode.InvalidArgument => 400,
        StatusCode.ResourceExhausted or StatusCode.Unavailable => 503,
        StatusCode.Unauthenticated => 401,
        StatusCode.PermissionDenied => 403,
        StatusCode.NotFound => 404,
        StatusCode.AlreadyExists => 409,
        _ => 500,
    };

    private static RequestPriority ParsePriority(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "high" => RequestPriority.High,
        "max" or "highest" => RequestPriority.Highest,
        _ => RequestPriority.Normal,
    };

    private static string NewRequestId() => Guid.NewGuid().ToString("N")[..8];

    private static async Task WriteErrorAsync(HttpContext context, int status, string message,
        string? code = null)
    {
        context.Response.StatusCode = status;
        if (status == StatusCodes.Status503ServiceUnavailable)
            context.Response.Headers.RetryAfter = "1";
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            error = new { message, type = "invalid_request_error", param = (string?)null, code },
        }), context.RequestAborted);
    }

    private sealed record PriorityUpdate(string Priority);
}
