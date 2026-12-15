using Grpc.Core;
using Grpc.Core.Interceptors;
using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.SocketOwner.ControlPlane;

/// <summary>Xác thực role/epoch/capability trước mọi Owner control RPC.</summary>
public sealed class OwnerRoleAuthorizationInterceptor(
    IReadOnlyDictionary<OwnerRole, OwnerRoleConnection> connections) : Interceptor
{
    public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request,
        ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        Authorize(context);
        return continuation(request, context);
    }

    public override Task ServerStreamingServerHandler<TRequest, TResponse>(TRequest request,
        IServerStreamWriter<TResponse> responseStream, ServerCallContext context,
        ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        Authorize(context);
        return continuation(request, responseStream, context);
    }

    private void Authorize(ServerCallContext context)
    {
        var role = context.RequestHeaders.GetValue("x-owner-role") switch
        {
            "ui" => OwnerRole.Ui,
            "updater" => OwnerRole.Updater,
            _ => throw new RpcException(new Status(StatusCode.Unauthenticated, "Owner role is invalid.")),
        };
        if (!connections.TryGetValue(role, out var connection))
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Owner role is invalid."));
        var capability = context.RequestHeaders.GetValue("x-router-capability");
        var epoch = context.RequestHeaders.GetValue("x-router-generation");
        CapabilityAuthorization.Authorize(connection.Capability, capability,
            connection.OwnerEpoch.ToString(), epoch ?? string.Empty);
        OwnerControlAuthorization.Authorize(connection, connection.OwnerEpoch, Operation(context.Method));
    }

    private static OwnerOperation Operation(string method) => method switch
    {
        var value when value.EndsWith("/Cancel", StringComparison.Ordinal) => OwnerOperation.CancelRequest,
        var value when value.EndsWith("/SetPriority", StringComparison.Ordinal) => OwnerOperation.SetPriority,
        var value when value.EndsWith("/InvalidateConfiguration", StringComparison.Ordinal) =>
            OwnerOperation.InvalidateConfiguration,
        var value when value.EndsWith("/PrepareHandoff", StringComparison.Ordinal)
            || value.EndsWith("/CancelHandoff", StringComparison.Ordinal)
            || value.EndsWith("/BeginOwnerUpdate", StringComparison.Ordinal)
            || value.EndsWith("/ResumeOwnerUpdate", StringComparison.Ordinal) => OwnerOperation.PrepareHandoff,
        var value when value.EndsWith("/Shutdown", StringComparison.Ordinal) => OwnerOperation.ShutdownOwner,
        _ => OwnerOperation.ReadObservability,
    };
}
