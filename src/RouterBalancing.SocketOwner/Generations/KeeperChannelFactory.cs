using System.IO.Pipes;
using Grpc.Net.Client;

namespace RouterBalancing.SocketOwner.Generations;

/// <summary>Tạo gRPC channel tới Keeper qua named pipe với giới hạn hữu hạn.</summary>
public static class KeeperChannelFactory
{
    /// <summary>Giới hạn message gồm public body 32 MiB và protobuf overhead.</summary>
    public const int MaxMessageBytes = Contracts.Keeper.V1.KeeperTransportLimits.MessageBytes;

    /// <summary>
    /// Tạo channel HTTP/2 với multiple connections để queued calls không tích tụ vô hạn
    /// sau stream limit của một connection.
    /// </summary>
    public static GrpcChannel Create(string pipeName, string? capability = null, Guid? generationId = null,
        string? ownerRole = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        if ((capability is null) != (generationId is null))
            throw new ArgumentException("Capability and generation identity must be supplied together.");
        var handler = new SocketsHttpHandler
        {
            EnableMultipleHttp2Connections = true,
            ConnectCallback = async (_, cancellationToken) =>
            {
                var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await stream.ConnectAsync(cancellationToken);
                return stream;
            },
        };
        HttpMessageHandler pipeline = handler;
        if (capability is not null)
            pipeline = new CapabilityHeaderHandler(handler, capability, generationId!.Value, ownerRole);

        return GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = pipeline,
            MaxReceiveMessageSize = MaxMessageBytes,
            MaxSendMessageSize = MaxMessageBytes,
        });
    }

    private sealed class CapabilityHeaderHandler(
        HttpMessageHandler innerHandler, string capability, Guid generationId, string? ownerRole)
        : DelegatingHandler(innerHandler)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            request.Headers.TryAddWithoutValidation("x-router-capability", capability);
            request.Headers.TryAddWithoutValidation("x-router-generation", generationId.ToString());
            if (ownerRole is not null) request.Headers.TryAddWithoutValidation("x-owner-role", ownerRole);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
