using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.Handoff;

namespace RouterBalancing.SocketOwner.ControlPlane;

/// <summary>Control plane cho UI/updater đọc và điều khiển generation đang đăng ký.</summary>
public sealed class OwnerControlService
{
    private readonly GenerationClientRegistry registry;
    private readonly GenerationHandoffCoordinator? coordinator;

    /// <summary>Tạo control service; coordinator bật handoff observability khi có hai generations.</summary>
    public OwnerControlService(GenerationClientRegistry registry,
        GenerationHandoffCoordinator? coordinator = null)
    {
        this.registry = registry;
        this.coordinator = coordinator;
    }

    /// <summary>Đọc snapshot handoff và dispatch lease hiện tại.</summary>
    public Task<HandoffObservabilitySnapshot> GetHandoffAsync() =>
        (coordinator ?? throw new InvalidOperationException("No handoff coordinator is configured."))
        .GetObservabilityAsync();

    /// <summary>Đăng ký generation và handshake.</summary>
    public Task RegisterAsync(Guid generationId, string pipeName) => registry.RegisterAsync(generationId, pipeName);

    /// <summary>Đọc snapshot generation.</summary>
    public Task<GenerationStatus> GetStatusAsync() =>
        registry.Current.Control.GetStatusAsync(new StatusRequest
        {
            GenerationId = registry.Current.Id.ToString(),
        }).ResponseAsync;

    /// <summary>Đọc toàn bộ request còn trong queue.</summary>
    public Task<QueuedList> ListQueuedAsync() =>
        registry.Current.Control.ListQueuedAsync(new StatusRequest
        {
            GenerationId = registry.Current.Id.ToString(),
        }).ResponseAsync;

    /// <summary>Đọc một request còn trong queue.</summary>
    public Task<QueuedReply> GetQueuedAsync(string requestId) =>
        registry.Current.Control.GetQueuedAsync(new QueuedLookup { RequestId = requestId }).ResponseAsync;

    /// <summary>Hủy request theo id.</summary>
    public Task<CancelResponse> CancelAsync(string requestId) =>
        registry.Current.Requests.CancelAsync(new CancelRequest
        {
            RequestId = requestId,
            GenerationId = registry.Current.Id.ToString(),
        }).ResponseAsync;

    /// <summary>Đổi priority request theo id.</summary>
    public Task<SetPriorityResponse> SetPriorityAsync(string requestId, RequestPriority priority) =>
        registry.Current.Requests.SetPriorityAsync(new SetPriorityRequest
        {
            RequestId = requestId,
            GenerationId = registry.Current.Id.ToString(),
            Priority = priority,
        }).ResponseAsync;

    /// <summary>Yêu cầu generation hiện tại dừng sau khi được phép retire.</summary>
    public Task<Acknowledgement> ShutdownAsync() =>
        registry.Current.Control.ShutdownAsync(new HandoffCommand
        {
            GenerationId = registry.Current.Id.ToString(),
        }).ResponseAsync;
}
