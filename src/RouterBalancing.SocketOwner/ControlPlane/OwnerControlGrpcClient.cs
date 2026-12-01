using Grpc.Net.Client;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.SocketOwner.Generations;
using OwnerControlGrpc = RouterBalancing.Contracts.Owner.V1.OwnerControlService;

namespace RouterBalancing.SocketOwner.ControlPlane;

/// <summary>Authenticated gRPC client cho MAUI UI và unelevated update broker.</summary>
public sealed class OwnerControlGrpcClient : IOwnerControlClient, IDisposable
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

    public Task<GenerationStatus> GetStatusAsync() =>
        _client.GetStatusAsync(new StatusRequest()).ResponseAsync;

    /// <summary>Đọc handoff snapshot để kiểm chứng activation commit.</summary>
    public Task<HandoffSnapshot> GetHandoffAsync() =>
        _client.GetHandoffAsync(new StatusRequest()).ResponseAsync;

    public Task<QueuedList> ListQueuedAsync() =>
        _client.ListQueuedAsync(new StatusRequest()).ResponseAsync;

    public Task<QueuedReply> GetQueuedAsync(string requestId) =>
        _client.GetQueuedAsync(new QueuedLookup { RequestId = requestId }).ResponseAsync;

    public Task<CancelResponse> CancelAsync(string requestId) =>
        _client.CancelAsync(new CancelRequest { RequestId = requestId }).ResponseAsync;

    public Task<SetPriorityResponse> SetPriorityAsync(string requestId, RequestPriority priority) =>
        _client.SetPriorityAsync(new SetPriorityRequest { RequestId = requestId, Priority = priority }).ResponseAsync;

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
    public Task<Acknowledgement> StopListenerAsync() =>
        _client.ShutdownAsync(new HandoffCommand()).ResponseAsync;

    /// <inheritdoc/>
    public async Task<IReadOnlyList<KeeperEvent>> WatchEventsAsync(ulong afterEventId,
        IReadOnlyCollection<string> areas)
    {
        var request = new EventsRequest { AfterEventId = afterEventId };
        request.EventAreas.AddRange(areas);
        var result = new List<KeeperEvent>();
        using var call = _client.WatchEvents(request);
        while (await call.ResponseStream.MoveNext(CancellationToken.None)) result.Add(call.ResponseStream.Current);
        return result;
    }

    /// <summary>Đóng channel mà không thay đổi generation lifetime.</summary>
    public void Dispose() => _channel.Dispose();
}
