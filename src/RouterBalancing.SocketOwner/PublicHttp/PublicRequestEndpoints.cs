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
        app.MapGet("/health", () => Results.Text("OK"));
        app.MapPost("/v1/chat/completions", (HttpContext context) =>
            ForwardAsync(context, registry, ProxyEndpoint.Chat));
        app.MapPost("/v1/responses", (HttpContext context) =>
            ForwardAsync(context, registry, ProxyEndpoint.Responses));
        app.MapPost("/v1/requests/{id}/cancel", async (string id, HttpContext context) =>
        {
            var response = await registry.Current.Requests.CancelAsync(new CancelRequest
            {
                RequestId = id,
                GenerationId = registry.Current.Id.ToString(),
                OwnershipRevision = 0,
            }, cancellationToken: context.RequestAborted);
            switch (response.Result)
            {
                case CancelResponse.Types.Result.Cancelled:
                    await context.Response.WriteAsJsonAsync(new { cancelled = true });
                    break;
                case CancelResponse.Types.Result.NotCancellable:
                    await WriteErrorAsync(context, 409, $"The request '{id}' is not cancellable");
                    break;
                default:
                    await WriteErrorAsync(context, 404, $"The request '{id}' does not exist");
                    break;
            }
        });
        app.MapPost("/v1/requests/{id}/priority", async (string id, PriorityUpdate update, HttpContext context) =>
        {
            var priority = ParsePriority(update.Priority);
            var response = await registry.Current.Requests.SetPriorityAsync(new SetPriorityRequest
            {
                RequestId = id,
                GenerationId = registry.Current.Id.ToString(),
                OwnershipRevision = 0,
                Priority = priority,
            }, cancellationToken: context.RequestAborted);
            switch (response.Result)
            {
                case SetPriorityResponse.Types.Result.Updated:
                    await context.Response.WriteAsJsonAsync(new { updated = true });
                    break;
                case SetPriorityResponse.Types.Result.NotUpdatable:
                    await WriteErrorAsync(context, 409, $"The request '{id}' priority is not updatable");
                    break;
                default:
                    await WriteErrorAsync(context, 404, $"The request '{id}' does not exist");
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

        await using var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
        if (buffer.Length > RequestEnvelopeValidator.MaxBodyBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413RequestEntityTooLarge;
            return;
        }

        var state = new PublicResponseState();
        GenerationAdmission? admission = null;
        ClientExchange? exchange = null;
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

            context.Response.Headers["X-Request-Id"] = requestId;
            context.Response.Headers["X-Connection-Id"] = context.Connection.Id;
            var call = generation.Requests.Execute(envelope, cancellationToken: context.RequestAborted);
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
                if (!await moveNext) break;
                moveNext = null;
                var frame = call.ResponseStream.Current;
                if (frame.PayloadCase == ResponseFrame.PayloadOneofCase.Terminal
                    && frame.Terminal.FailureKind == "withdrawn")
                {
                    await exchange.WaitForReassignmentAsync(frame.OwnershipRevision,
                        context.RequestAborted);
                    if (exchange.GenerationId == generation.Id
                        && exchange.OwnershipRevision == frame.OwnershipRevision)
                        throw new InvalidOperationException("Withdrawal could not be reassigned safely.");
                    call.Dispose();
                    generation = registry.Get(exchange.GenerationId);
                    envelope = CreateEnvelope(exchange);
                    call = generation.Requests.Execute(envelope,
                        cancellationToken: context.RequestAborted);
                    moveNext = null;
                    state.LastSequence = 0;
                    continue;
                }
                if (frame.PayloadCase == ResponseFrame.PayloadOneofCase.Accepted)
                {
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
        }
        finally
        {
            if (exchange is not null) registry.Exchanges.Remove(exchange);
            admission?.Dispose();
        }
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
        StatusCode.ResourceExhausted => 503,
        StatusCode.Unauthenticated => 401,
        StatusCode.PermissionDenied => 403,
        StatusCode.NotFound => 404,
        StatusCode.AlreadyExists => 409,
        _ => 500,
    };

    private static RequestPriority ParsePriority(string? value) => value switch
    {
        "max" or "highest" => RequestPriority.Highest,
        "high" => RequestPriority.High,
        _ => RequestPriority.Normal,
    };

    private static string NewRequestId() => Guid.NewGuid().ToString("N")[..8];

    private static async Task WriteErrorAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        if (status == StatusCodes.Status503ServiceUnavailable)
            context.Response.Headers.RetryAfter = "1";
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            error = new { message, type = "invalid_request_error", param = (string?)null, code = (string?)null },
        }), context.RequestAborted);
    }

    private sealed record PriorityUpdate(string Priority);
}
