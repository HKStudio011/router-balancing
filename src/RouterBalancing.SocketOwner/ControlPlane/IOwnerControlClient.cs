using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.SocketOwner.ControlPlane;

/// <summary>Control operations mà MAUI adapter cần, dùng local hoặc remote implementation.</summary>
public interface IOwnerControlClient
{
    Task<GenerationStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<QueuedList> ListQueuedAsync(CancellationToken cancellationToken = default);
    Task<QueuedReply> GetQueuedAsync(string requestId, CancellationToken cancellationToken = default);
    Task<CancelResponse> CancelAsync(string requestId, CancellationToken cancellationToken = default);
    Task<SetPriorityResponse> SetPriorityAsync(string requestId, RequestPriority priority,
        CancellationToken cancellationToken = default);
    Task<bool> InvalidateConfigurationAsync(ulong revision, IReadOnlyCollection<string> changedAreas);
    Task<Acknowledgement> StopListenerAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<KeeperEvent>> WatchEventsAsync(ulong afterEventId,
        IReadOnlyCollection<string> areas, string? generationId = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Handoff status query dành cho remote Owner client.</summary>
public interface IOwnerHandoffClient
{
    Task<RouterBalancing.Contracts.Owner.V1.HandoffSnapshot> GetHandoffAsync(
        CancellationToken cancellationToken = default);
    Task<Acknowledgement> CancelHandoffAsync(CancellationToken cancellationToken = default);
}
