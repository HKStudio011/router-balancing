using Grpc.Core;
using Grpc.Core.Interceptors;
using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.Keeper.Hosting;

/// <summary>Authorize capability và generation trước khi bất kỳ Keeper handler nào mutate state.</summary>
public sealed class KeeperRpcAuthorizationInterceptor(GenerationBootstrap bootstrap) : Interceptor
{
    /// <inheritdoc/>
    public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request,
        ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        Authorize(request, context);
        return continuation(request, context);
    }

    /// <inheritdoc/>
    public override Task ServerStreamingServerHandler<TRequest, TResponse>(TRequest request,
        IServerStreamWriter<TResponse> responseStream, ServerCallContext context,
        ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        Authorize(request, context);
        return continuation(request, responseStream, context);
    }

    private void Authorize<TRequest>(TRequest request, ServerCallContext context)
    {
        var capability = context.RequestHeaders.GetValue("x-router-capability");
        var metadataGeneration = context.RequestHeaders.GetValue("x-router-generation");
        CapabilityAuthorization.Authorize(bootstrap.Capability, capability,
            bootstrap.GenerationId.ToString(), metadataGeneration ?? string.Empty);
        CapabilityAuthorization.Authorize(bootstrap.Capability, capability,
            bootstrap.GenerationId.ToString(), RequestGeneration(request, metadataGeneration) ?? string.Empty);
    }

    private static string? RequestGeneration<TRequest>(TRequest request, string? metadataGeneration) =>
        request switch
        {
            HandshakeRequest value => value.GenerationId,
            RequestEnvelope value => value.GenerationId,
            CancelRequest value => value.GenerationId,
            SetPriorityRequest value => value.GenerationId,
            StatusRequest value => value.GenerationId,
            HandoffCommand value => value.GenerationId,
            ActivateRequest value => value.Command?.GenerationId,
            ConfigurationRevision value => value.GenerationId,
            EventsRequest value => value.GenerationId,
            QueuedLookup => metadataGeneration,
            _ => metadataGeneration,
        };
}
