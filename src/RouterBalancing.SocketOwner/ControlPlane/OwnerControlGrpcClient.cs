using Grpc.Core;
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
        NormalizeCancellationAsync(_client.GetStatusAsync(new StatusRequest(),
            cancellationToken: cancellationToken).ResponseAsync, cancellationToken);

    /// <summary>Đọc handoff snapshot để kiểm chứng activation commit.</summary>
    public Task<HandoffSnapshot> GetHandoffAsync(CancellationToken cancellationToken = default) =>
        NormalizeCancellationAsync(_client.GetHandoffAsync(new StatusRequest(),
            cancellationToken: cancellationToken).ResponseAsync, cancellationToken);

    public Task<QueuedList> ListQueuedAsync(CancellationToken cancellationToken = default) =>
        NormalizeCancellationAsync(_client.ListQueuedAsync(new StatusRequest(),
            cancellationToken: cancellationToken).ResponseAsync, cancellationToken);

    public Task<QueuedReply> GetQueuedAsync(string requestId, CancellationToken cancellationToken = default) =>
        NormalizeCancellationAsync(_client.GetQueuedAsync(new QueuedLookup { RequestId = requestId },
            cancellationToken: cancellationToken).ResponseAsync, cancellationToken);

    public Task<CancelResponse> CancelAsync(string requestId, CancellationToken cancellationToken = default) =>
        NormalizeCancellationAsync(_client.CancelAsync(new CancelRequest { RequestId = requestId },
            cancellationToken: cancellationToken).ResponseAsync, cancellationToken);

    public Task<SetPriorityResponse> SetPriorityAsync(string requestId, RequestPriority priority,
        CancellationToken cancellationToken = default) =>
        NormalizeCancellationAsync(_client.SetPriorityAsync(new SetPriorityRequest
        {
            RequestId = requestId,
            Priority = priority,
        }, cancellationToken: cancellationToken).ResponseAsync, cancellationToken);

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

    /// <summary>Yêu cầu controlled rollback trước activation; không cancel process Owner.</summary>
    public Task<Acknowledgement> CancelHandoffAsync(CancellationToken cancellationToken = default) =>
        NormalizeCancellationAsync(_client.CancelHandoffAsync(new Google.Protobuf.WellKnownTypes.Empty(),
            cancellationToken: cancellationToken).ResponseAsync, cancellationToken);

    /// <summary>Drain Owner và lấy reconnect metadata cho Owner-only update.</summary>
    public async Task<GenerationBootstrap> PrepareOwnerUpdateAsync(CancellationToken cancellationToken = default)
    {
        var response = await _client.BeginOwnerUpdateAsync(new Google.Protobuf.WellKnownTypes.Empty(),
            cancellationToken: cancellationToken);
        if (!Guid.TryParse(response.GenerationId, out var generationId))
            throw new InvalidDataException("Owner reconnect generation identity is invalid.");
        return new GenerationBootstrap(response.PipeName, generationId, response.Capability,
            response.ProcessStartedUtcTicks, ReleaseId: response.ReleaseId);
    }

    /// <summary>Mở lại admission khi update bị hủy trước khi Owner process dừng.</summary>
    public Task<Acknowledgement> ResumeOwnerUpdateAsync(CancellationToken cancellationToken = default) =>
        NormalizeCancellationAsync(_client.ResumeOwnerUpdateAsync(new Google.Protobuf.WellKnownTypes.Empty(),
            cancellationToken: cancellationToken).ResponseAsync, cancellationToken);

    /// <inheritdoc/>
    public Task<Acknowledgement> StopListenerAsync(CancellationToken cancellationToken = default) =>
        NormalizeCancellationAsync(_client.ShutdownAsync(new HandoffCommand(),
            cancellationToken: cancellationToken).ResponseAsync, cancellationToken);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<KeeperEvent>> WatchEventsAsync(ulong afterEventId,
        IReadOnlyCollection<string> areas, string? generationId = null,
        CancellationToken cancellationToken = default)
    {
        var request = new EventsRequest { AfterEventId = afterEventId, GenerationId = generationId ?? string.Empty };
        request.EventAreas.AddRange(areas);
        var result = new List<KeeperEvent>();
        try
        {
            using var call = _client.WatchEvents(request);
            while (await call.ResponseStream.MoveNext(cancellationToken)) result.Add(call.ResponseStream.Current);
            return result;
        }
        catch (RpcException ex) when (cancellationToken.IsCancellationRequested
            && ex.StatusCode == StatusCode.Cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private static async Task<T> NormalizeCancellationAsync<T>(Task<T> call,
        CancellationToken cancellationToken)
    {
        try
        {
            return await call;
        }
        catch (RpcException ex) when (cancellationToken.IsCancellationRequested
            && ex.StatusCode == StatusCode.Cancelled)
        {
            // Consumers của IOwnerControlClient xử lý cancellation bằng OCE, không phụ thuộc transport.
            throw new OperationCanceledException(cancellationToken);
        }
    }

    /// <summary>Đóng channel mà không thay đổi generation lifetime.</summary>
    public void Dispose() => _channel.Dispose();
}
