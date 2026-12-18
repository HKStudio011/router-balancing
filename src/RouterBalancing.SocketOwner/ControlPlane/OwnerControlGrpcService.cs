using System.Text.Json;
using System.Text.Json.Serialization;
using Grpc.Core;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.Handoff;
using OwnerControlGrpc = RouterBalancing.Contracts.Owner.V1.OwnerControlService;

namespace RouterBalancing.SocketOwner.ControlPlane;

/// <summary>Authenticated Owner control surface cho UI và update broker.</summary>
public sealed class OwnerControlGrpcService(
    OwnerControlService control, GenerationUpdateService updates)
    : OwnerControlGrpc.OwnerControlServiceBase
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
    };
    private long _configurationRevision;
    private readonly SemaphoreSlim _configurationSync = new(1, 1);
    public override Task<GenerationStatus> GetStatus(StatusRequest request, ServerCallContext context) =>
        control.GetStatusAsync(context.CancellationToken);

    public override async Task<HandoffSnapshot> GetHandoff(StatusRequest request, ServerCallContext context)
    {
        var snapshot = await control.GetHandoffAsync();
        if (snapshot.State == HandoffLifecycleState.Aborted)
        {
            await updates.WaitForRollbackCleanupIfAbortedAsync(snapshot.HandoffId,
                Guid.Parse(snapshot.New.GenerationId), context.CancellationToken);
        }
        return new HandoffSnapshot
        {
            HandoffId = snapshot.HandoffId.ToString(),
            HandoffEpoch = snapshot.HandoffEpoch,
            State = snapshot.State.ToString(),
            DispatchOwnerGenerationId = snapshot.DispatchOwnerGenerationId.ToString(),
            Old = snapshot.Old,
            New = snapshot.New,
            FailureReason = snapshot.FailureReason ?? string.Empty,
        };
    }

    public override Task<QueuedList> ListQueued(StatusRequest request, ServerCallContext context) =>
        control.ListQueuedAsync(context.CancellationToken);

    public override Task<QueuedReply> GetQueued(QueuedLookup request, ServerCallContext context) =>
        control.GetQueuedAsync(request.RequestId, context.CancellationToken);

    public override Task<CancelResponse> Cancel(CancelRequest request, ServerCallContext context) =>
        control.CancelAsync(request.RequestId, context.CancellationToken);

    public override Task<SetPriorityResponse> SetPriority(SetPriorityRequest request, ServerCallContext context) =>
        control.SetPriorityAsync(request.RequestId, request.Priority, context.CancellationToken);

    public override async Task<Acknowledgement> InvalidateConfiguration(ConfigurationRevision request,
        ServerCallContext context)
    {
        await _configurationSync.WaitAsync(context.CancellationToken);
        try
        {
            var revision = checked((ulong)Interlocked.Increment(ref _configurationRevision));
            return new Acknowledgement
            {
                Accepted = await control.InvalidateConfigurationAsync(revision,
                    request.ChangedAreas.ToArray()),
                Revision = revision,
            };
        }
        finally
        {
            _configurationSync.Release();
        }
    }

    public override async Task WatchEvents(EventsRequest request,
        IServerStreamWriter<KeeperEvent> responseStream, ServerCallContext context)
    {
        foreach (var item in await control.WatchEventsAsync(request.AfterEventId,
                     request.EventAreas.ToArray(), request.GenerationId, context.CancellationToken))
            await responseStream.WriteAsync(item, context.CancellationToken);
    }

    /// <summary>Planned Owner update: chặn admission, drain và trả reconnect metadata.</summary>
    public override async Task<GetOwnerReconnectResponse> BeginOwnerUpdate(Google.Protobuf.WellKnownTypes.Empty request,
        ServerCallContext context)
    {
        var reconnect = await control.PrepareOwnerUpdateAsync(context.CancellationToken);
        return new GetOwnerReconnectResponse
        {
            GenerationId = reconnect.GenerationId.ToString(),
            PipeName = reconnect.PipeName,
            Capability = reconnect.Capability,
            ProcessStartedUtcTicks = reconnect.ProcessStartedUtcTicks,
            ReleaseId = reconnect.ReleaseId,
        };
    }

    /// <summary>Mở lại admission khi update bị hủy trước khi Owner process dừng.</summary>
    public override async Task<Acknowledgement> ResumeOwnerUpdate(Google.Protobuf.WellKnownTypes.Empty request,
        ServerCallContext context)
    {
        await control.ResumeOwnerUpdateAsync();
        return new Acknowledgement { Accepted = true };
    }

    /// <summary>Operator stop: retire registered processes rồi dừng Owner listener.</summary>
    public override async Task<Acknowledgement> Shutdown(HandoffCommand request, ServerCallContext context)
    {
        await updates.StopListenerAsync();
        return new Acknowledgement { Accepted = true };
    }

    public override Task<Acknowledgement> CancelHandoff(Google.Protobuf.WellKnownTypes.Empty request,
        ServerCallContext context) => updates.CancelHandoffAsync(context.CancellationToken);

    public override async Task<Acknowledgement> PrepareHandoff(PrepareHandoffRequest request,
        ServerCallContext context)
    {
        var componentManifest = Path.Combine(request.FinalDirectory, "component-manifest.json");
        if (File.Exists(componentManifest))
        {
            var manifest = JsonSerializer.Deserialize<ComponentUpdateManifest>(
                await File.ReadAllTextAsync(componentManifest, context.CancellationToken), ManifestJsonOptions)
                ?? throw new InvalidDataException("Component manifest is missing.");
            var actions = ComponentUpdatePlanner.Build(manifest).Actions;
            if (actions.Count == 1 && actions[0].Component == ComponentKind.Keeper)
                await updates.PrepareKeeperOnlyAsync(manifest, request, context.CancellationToken);
            else if (actions.Any(action => action.Component == ComponentKind.Keeper))
                await updates.PrepareCombinedKeeperAsync(manifest, request, context.CancellationToken);
            else
                throw new InvalidDataException("Owner handoff only accepts a Keeper or combined component plan.");
            return new Acknowledgement { Accepted = true };
        }
        await updates.PrepareAsync(request, context.CancellationToken);
        return new Acknowledgement { Accepted = true };
    }
}
