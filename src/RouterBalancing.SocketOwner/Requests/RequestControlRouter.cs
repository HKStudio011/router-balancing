using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.SocketOwner.Generations;

namespace RouterBalancing.SocketOwner.Requests;

/// <summary>Route cancel/priority theo request ownership thay vì dispatch generation hiện tại.</summary>
public sealed class RequestControlRouter(GenerationClientRegistry generations)
{
    /// <summary>Áp dụng public credential/rate-limit policy trước khi route control.</summary>
    public async Task<ControlAuthorizationResponse> AuthorizeAsync(string requestId,
        IReadOnlyDictionary<string, string> publicHeaders, CancellationToken cancellationToken = default)
    {
        if (!TryOwner(requestId, out var exchange, out var generation))
        {
            var current = generations.Current;
            var fallback = new ControlAuthorizationRequest { GenerationId = current.Id.ToString() };
            foreach (var header in publicHeaders) fallback.PublicHeaders.Add(header.Key, header.Value);
            var authorization = await current.Requests.AuthorizeControlAsync(fallback,
                cancellationToken: cancellationToken);
            return authorization.StatusCode == 200
                ? new ControlAuthorizationResponse { StatusCode = 404, ContentType = "application/json" }
                : authorization;
        }
        var request = new ControlAuthorizationRequest { GenerationId = exchange.GenerationId.ToString() };
        foreach (var header in publicHeaders) request.PublicHeaders.Add(header.Key, header.Value);
        return await generation.Requests.AuthorizeControlAsync(request, cancellationToken: cancellationToken);
    }

    /// <summary>Hủy request trên generation đang sở hữu nó.</summary>
    public async Task<CancelResponse> CancelAsync(string requestId, CancellationToken cancellationToken = default)
    {
        if (!TryOwner(requestId, out var exchange, out var generation))
            return new CancelResponse { Result = CancelResponse.Types.Result.NotFound };
        return await generation.Requests.CancelAsync(new CancelRequest
        {
            RequestId = exchange.RequestId,
            GenerationId = exchange.GenerationId.ToString(),
            OwnershipRevision = exchange.OwnershipRevision,
        }, cancellationToken: cancellationToken);
    }

    /// <summary>Đổi priority và cập nhật ownership copy chỉ sau khi Keeper xác nhận.</summary>
    public async Task<SetPriorityResponse> SetPriorityAsync(string requestId, RequestPriority priority,
        CancellationToken cancellationToken = default)
    {
        if (!TryOwner(requestId, out var exchange, out var generation))
            return new SetPriorityResponse { Result = SetPriorityResponse.Types.Result.NotFound };
        var response = await generation.Requests.SetPriorityAsync(new SetPriorityRequest
        {
            RequestId = exchange.RequestId,
            GenerationId = exchange.GenerationId.ToString(),
            OwnershipRevision = exchange.OwnershipRevision,
            Priority = priority,
        }, cancellationToken: cancellationToken);
        if (response.Result == SetPriorityResponse.Types.Result.Updated)
            exchange.UpdatePriority(priority);
        return response;
    }

    private bool TryOwner(string requestId, out ClientExchange exchange, out GenerationClient generation)
    {
        try
        {
            exchange = generations.Exchanges.Get(requestId);
            generation = generations.Get(exchange.GenerationId);
            return true;
        }
        catch (KeyNotFoundException)
        {
            exchange = null!;
            generation = null!;
            return false;
        }
        catch (InvalidOperationException)
        {
            exchange = null!;
            generation = null!;
            return false;
        }
    }
}
