using Grpc.Net.Client;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.SocketOwner.Generations;
using OwnerControlGrpc = RouterBalancing.Contracts.Owner.V1.OwnerControlService;

namespace RouterBalancing.SocketOwner.ControlPlane;

/// <summary>Authenticated gRPC client cho MAUI UI và unelevated update broker.</summary>
public sealed class OwnerControlGrpcClient : IOwnerControlClient, IOwnerHandoffClient, IDisposable
{
    private readonly GrpcChannel _channel;
    private readonly OwnerControlGrpc.OwnerControlServiceClient _client;

    /// <summary>Tạo client từ DPAPI-protected role connection.</summary>
    public OwnerControlGrpcClient(OwnerRoleConnection connection)
    {
        _channel = KeeperChannelFactory.Create(connection.PipeName, connection.Capability,
            connection.OwnerEpoch, connection.Role.ToString().ToLowerInvariant());
        _client = new OwnerControlGrpc.OwnerControlServiceClient(_channel);
    }

    public Task<GenerationStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        _client.GetStatusAsync(new StatusRequest(), cancellationToken: cancellationToken).ResponseAsync;

    /// <summary>Đọc handoff snapshot để kiểm chứng activation commit.</summary>
    public Task<HandoffSnapshot> GetHandoffAsync() =>
        _client.GetHandoffAsync(new StatusRequest()).ResponseAsync;

    public Task<QueuedList> ListQueuedAsync(CancellationToken cancellationToken = default) =>
        _client.ListQueuedAsync(new StatusRequest(), cancellationToken: cancellationToken).ResponseAsync;

    public Task<QueuedReply> GetQueuedAsync(string requestId, CancellationToken cancellationToken = default) =>
        _client.GetQueuedAsync(new QueuedLookup { RequestId = requestId }, cancellationToken: cancellationToken).ResponseAsync;

    public Task<CancelResponse> CancelAsync(string requestId, CancellationToken cancellationToken = default) =>
        _client.CancelAsync(new CancelRequest { RequestId = requestId }, cancellationToken: cancellationToken).ResponseAsync;

    public Task<SetPriorityResponse> SetPriorityAsync(string requestId, RequestPriority priority,
        CancellationToken cancellationToken = default) =>
        _client.SetPriorityAsync(new SetPriorityRequest { RequestId = requestId, Priority = priority },
            cancellationToken: cancellationToken).ResponseAsync;

    /// <inheritdoc/>
    public async Task<bool> InvalidateConfigurationAsync(ulong revision,
        IReadOnlyCollection<string> changedAreas)
    {
        var request = new ConfigurationRevision { Revision = revision };
        request.ChangedAreas.AddRange(changedAreas);
        return (await _client.InvalidateConfigurationAsync(request)).Accepted;
    }

    /// <summary>Updater chỉ yêu cầu prepare; Owner tự điều phối activation.</summary>
    public Task<Acknowledgement> PrepareHandoffAsync(PrepareHandoffRequest request) =>
        _client.PrepareHandoffAsync(request).ResponseAsync;

    /// <inheritdoc/>
    public Task<Acknowledgement> StopListenerAsync(CancellationToken cancellationToken = default) =>
        _client.ShutdownAsync(new HandoffCommand(), cancellationToken: cancellationToken).ResponseAsync;

    /// <inheritdoc/>
    public async Task<IReadOnlyList<KeeperEvent>> WatchEventsAsync(ulong afterEventId,
        IReadOnlyCollection<string> areas, CancellationToken cancellationToken = default)
    {
        var request = new EventsRequest { AfterEventId = afterEventId };
        request.EventAreas.AddRange(areas);
        var result = new List<KeeperEvent>();
        using var call = _client.WatchEvents(request);
        while (await call.ResponseStream.MoveNext(cancellationToken)) result.Add(call.ResponseStream.Current);
        return result;
    }

    /// <summary>Đóng channel mà không thay đổi generation lifetime.</summary>
    public void Dispose() => _channel.Dispose();
}
