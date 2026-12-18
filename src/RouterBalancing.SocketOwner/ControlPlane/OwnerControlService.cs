using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.Handoff;
using RouterBalancing.SocketOwner.Requests;

namespace RouterBalancing.SocketOwner.ControlPlane;

/// <summary>Control plane cho UI/updater đọc và điều khiển generation đang đăng ký.</summary>
public sealed class OwnerControlService : IOwnerControlClient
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

    /// <summary>Chặn admission và drain writers trước Owner-only update, rồi trả reconnect metadata.</summary>
    public async Task<GenerationBootstrap> PrepareOwnerUpdateAsync(CancellationToken cancellationToken = default)
    {
        var current = registry.Current;
        registry.PauseIngress();
        try
        {
            foreach (var generation in registry.Snapshot())
            {
                await registry.WaitForSubmissionsAsync(generation.Id, cancellationToken);
                await registry.WaitForPublicWritersAsync(generation.Id, cancellationToken);
            }
            var status = await GetStatusAsync(cancellationToken);
            if (status.PendingCount != 0 || status.InFlightCount != 0
                || status.UnsettledResponseCount != 0 || status.SchedulerActivityCount != 0)
            {
                throw new InvalidOperationException("Owner has not reached a quiescent update point.");
            }
            return current.Reconnect
                ?? throw new InvalidOperationException("Current generation has no reconnect metadata.");
        }
        catch
        {
            registry.ResumeIngress();
            throw;
        }
    }

    /// <summary>Mở lại admission nếu Owner update bị hủy trước khi process dừng.</summary>
    public Task ResumeOwnerUpdateAsync()
    {
        registry.ResumeIngress();
        return Task.CompletedTask;
    }

    /// <summary>Đăng ký generation và handshake.</summary>
    public Task RegisterAsync(Guid generationId, string pipeName) => registry.RegisterAsync(generationId, pipeName);

    /// <summary>Đọc work counters tổng hợp từ mọi generation chưa retire.</summary>
    public async Task<GenerationStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        GenerationStatus? aggregate = null;
        var generations = registry.Snapshot();
        foreach (var generation in generations)
        {
            var status = await generation.Control.GetStatusAsync(new StatusRequest
            {
                GenerationId = generation.Id.ToString(),
            }, cancellationToken: cancellationToken);
            if (aggregate is null) aggregate = status.Clone();
            else
            {
                aggregate.PendingCount += status.PendingCount;
                aggregate.InFlightCount += status.InFlightCount;
                aggregate.UnsettledResponseCount += status.UnsettledResponseCount;
                aggregate.SchedulerActivityCount += status.SchedulerActivityCount;
                aggregate.HoldingRequestCount += status.HoldingRequestCount;
                aggregate.HoldingBufferedBytes += status.HoldingBufferedBytes;
            }
        }
        if (aggregate is not null)
        {
            aggregate.ReleaseId = registry.Ingress.ReleaseId;
            aggregate.GenerationIds.AddRange(generations.Select(generation => generation.Id.ToString()));
        }
        return aggregate ?? throw new InvalidOperationException("No generation is registered.");
    }

    /// <summary>Đọc toàn bộ request còn trong queue của cả old và new.</summary>
    public async Task<QueuedList> ListQueuedAsync(CancellationToken cancellationToken = default)
    {
        var result = new QueuedList();
        foreach (var generation in registry.Snapshot())
        {
            var queued = await generation.Control.ListQueuedAsync(new StatusRequest
            {
                GenerationId = generation.Id.ToString(),
            }, cancellationToken: cancellationToken);
            result.Requests.AddRange(queued.Requests);
        }
        return result;
    }

    /// <summary>Đọc một request trên generation đang sở hữu nó.</summary>
    public async Task<QueuedReply> GetQueuedAsync(string requestId, CancellationToken cancellationToken = default)
    {
        foreach (var generation in registry.Snapshot())
        {
            var queued = await generation.Control.GetQueuedAsync(
                new QueuedLookup { RequestId = requestId }, cancellationToken: cancellationToken);
            if (queued.Found) return queued;
        }
        return new QueuedReply { Found = false };
    }

    /// <summary>Hủy request theo ownership registry.</summary>
    public Task<CancelResponse> CancelAsync(string requestId, CancellationToken cancellationToken = default) =>
        new RequestControlRouter(registry).CancelAsync(requestId, cancellationToken);

    /// <summary>Đổi priority theo ownership registry.</summary>
    public Task<SetPriorityResponse> SetPriorityAsync(string requestId, RequestPriority priority,
        CancellationToken cancellationToken = default) =>
        new RequestControlRouter(registry).SetPriorityAsync(requestId, priority, cancellationToken);

    /// <summary>Broadcast configuration revision tới mọi live Keeper.</summary>
    public async Task<bool> InvalidateConfigurationAsync(ulong revision, IReadOnlyCollection<string> changedAreas)
    {
        foreach (var generation in registry.Snapshot())
        {
            var request = new ConfigurationRevision
            {
                GenerationId = generation.Id.ToString(),
                Revision = revision,
            };
            request.ChangedAreas.AddRange(changedAreas);
            var ack = await generation.Control.InvalidateConfigurationAsync(request);
            if (!ack.Accepted) return false;
        }
        return true;
    }

    /// <summary>Relay và giữ generation tag của trace/monitor/dataset/log/config events.</summary>
    public async Task<IReadOnlyList<KeeperEvent>> WatchEventsAsync(ulong afterEventId,
        IReadOnlyCollection<string> areas, string? generationId = null,
        CancellationToken cancellationToken = default)
    {
        var result = new List<KeeperEvent>();
        var generations = registry.Snapshot();
        if (!string.IsNullOrEmpty(generationId))
        {
            generations = generations.Where(generation =>
                string.Equals(generation.Id.ToString(), generationId, StringComparison.Ordinal)).ToList();
        }
        foreach (var generation in generations)
        {
            var request = new EventsRequest
            {
                GenerationId = generation.Id.ToString(),
                AfterEventId = afterEventId,
            };
            request.EventAreas.AddRange(areas);
            using var call = generation.Control.WatchEvents(request);
            while (await call.ResponseStream.MoveNext(cancellationToken))
                result.Add(call.ResponseStream.Current);
        }
        return result;
    }

    /// <summary>Stop listener theo operator action; local test host tương đương Shutdown.</summary>
    public Task<Acknowledgement> StopListenerAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new Acknowledgement { Accepted = true });
    }

    /// <summary>Yêu cầu generation hiện tại dừng sau khi được phép retire.</summary>
    public Task<Acknowledgement> ShutdownAsync() =>
        registry.Current.Control.ShutdownAsync(new HandoffCommand
        {
            GenerationId = registry.Current.Id.ToString(),
        }).ResponseAsync;
}
