using System.IO.Pipes;
using Grpc.Net.Client;

namespace RouterBalancing.SocketOwner.Generations;

/// <summary>Tạo gRPC channel tới Keeper qua named pipe với giới hạn hữu hạn.</summary>
public static class KeeperChannelFactory
{
    /// <summary>Giới hạn message theo protocol v1 (32 MiB).</summary>
    public const int MaxMessageBytes = 32 * 1024 * 1024;

    /// <summary>
    /// Tạo channel HTTP/2 với multiple connections để queued calls không tích tụ vô hạn
    /// sau stream limit của một connection.
    /// </summary>
    public static GrpcChannel Create(string pipeName)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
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

        return GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = handler,
            MaxReceiveMessageSize = MaxMessageBytes,
            MaxSendMessageSize = MaxMessageBytes,
        });
    }
}
