using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.SocketOwner.ControlPlane;

/// <summary>Control operations mà MAUI adapter cần, dùng local hoặc remote implementation.</summary>
public interface IOwnerControlClient
{
    Task<GenerationStatus> GetStatusAsync();
    Task<QueuedList> ListQueuedAsync();
    Task<QueuedReply> GetQueuedAsync(string requestId);
    Task<CancelResponse> CancelAsync(string requestId);
    Task<SetPriorityResponse> SetPriorityAsync(string requestId, RequestPriority priority);
    Task<bool> InvalidateConfigurationAsync(ulong revision, IReadOnlyCollection<string> changedAreas);
    Task<Acknowledgement> StopListenerAsync();
    Task<IReadOnlyList<KeeperEvent>> WatchEventsAsync(ulong afterEventId,
        IReadOnlyCollection<string> areas);
}
