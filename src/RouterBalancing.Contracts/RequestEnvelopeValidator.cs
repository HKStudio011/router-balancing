using Grpc.Core;

namespace RouterBalancing.Contracts.Keeper.V1;

/// <summary>Validation nghiệp vụ tối thiểu cho RequestEnvelope trước khi enqueue.</summary>
public static class RequestEnvelopeValidator
{
    /// <summary>Giới hạn hữu hạn của body/message theo protocol v1.</summary>
    public const int MaxBodyBytes = KeeperTransportLimits.PublicBodyBytes;

    /// <summary>Kiểm tra identity, enum và giới hạn body; không ghi body/secret vào error.</summary>
    public static void Validate(RequestEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.ProtocolMajor != 1)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Unsupported request protocol major."));
        if (string.IsNullOrWhiteSpace(envelope.RequestId))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Request ID is required."));
        if (!Guid.TryParse(envelope.GenerationId, out var generationId) || generationId == Guid.Empty)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Generation ID is invalid."));
        if (envelope.Endpoint is not (ProxyEndpoint.Chat or ProxyEndpoint.Responses))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Proxy endpoint is required."));
        if (envelope.Priority is not (RequestPriority.Normal or RequestPriority.High or RequestPriority.Highest))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Request priority is required."));
        if (envelope.InternalAttempt == 0)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Internal attempt must be positive."));
        if (envelope.EverDispatched)
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "A dispatched request cannot be submitted again."));
        if (envelope.Body.Length > MaxBodyBytes)
            throw new RpcException(new Status(StatusCode.ResourceExhausted, "Request body exceeds the protocol limit."));
    }
}
