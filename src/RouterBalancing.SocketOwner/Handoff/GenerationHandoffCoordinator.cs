using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.SocketOwner.Generations;

namespace RouterBalancing.SocketOwner.Handoff;

/// <summary>Điều phối old/new generation qua prepare, ingress cutover, seal và activation.</summary>
public sealed class GenerationHandoffCoordinator(GenerationClientRegistry registry,
    HandoffJournal? journal = null)
{
    private HandoffSession? _session;
    private ulong _epoch;

    /// <summary>Session hiện tại, null khi chưa prepare.</summary>
    public HandoffSession? Current => _session;

    /// <summary>Start và validate new generation ở Holding trước khi đổi ingress.</summary>
    public async Task PrepareAsync(Guid oldGenerationId, Guid newGenerationId, string newPipeName)
    {
        if (_session is not null && _session.State != HandoffLifecycleState.Committed)
            throw new InvalidOperationException("Another handoff is already in progress.");

        await registry.RegisterAsync(newGenerationId, newPipeName);
        _session = new HandoffSession(Guid.NewGuid(), ++_epoch, oldGenerationId, newGenerationId);
        _session.MarkReady();
    }

    /// <summary>Chuyển request mới sang new Holding; old tiếp tục drain.</summary>
    public async Task CutoverAsync()
    {
        var session = RequireSession();
        var newGeneration = registry.Get(session.NewGenerationId);
        var oldGeneration = registry.Get(session.OldGenerationId);
        var command = Command(session, session.NewGenerationId.ToString());
        var status = await newGeneration.Control.OpenIngressAsync(command);
        if (status.State != GenerationStatus.Types.State.HoldingIngress
            || !status.ReadyForIngress || status.DispatchAllowed)
            throw new InvalidOperationException("New generation is not ready for Holding ingress.");
        registry.SetIngress(session.NewGenerationId, holding: true);
        command.GenerationId = session.OldGenerationId.ToString();
        await oldGeneration.Control.CloseIngressAsync(command);
        session.BeginIngressCutover();
    }

    /// <summary>Seal old rồi commit dispatch lease cho new và retire old.</summary>
    public async Task ActivateAsync()
    {
        var session = RequireSession();
        var oldGeneration = registry.Get(session.OldGenerationId);
        var newGeneration = registry.Get(session.NewGenerationId);
        var command = Command(session, session.OldGenerationId.ToString());
        var seal = await oldGeneration.Control.TrySealAsync(command);
        if (!seal.Sealed)
            throw new InvalidOperationException("Old generation has not reached quiescence.");

        session.BeginActivation(new DrainCertificate(
            Guid.Parse(seal.Certificate.HandoffId), seal.Certificate.HandoffEpoch,
            Guid.Parse(seal.Certificate.GenerationId), seal.Certificate.SealedEpoch,
            seal.Certificate.CertificateRevision));
        session.CommitActivation();
        journal?.Record(session);
        registry.SetDispatchOwner(session.NewGenerationId);
        command.GenerationId = session.NewGenerationId.ToString();
        command.CommandRevision++;
        try
        {
            await newGeneration.Control.ActivateAsync(new ActivateRequest
            {
                Command = command,
                OldDrainCertificate = seal.Certificate,
                ActivationRevision = command.CommandRevision,
            });
        }
        catch (Grpc.Core.RpcException)
        {
            var status = await newGeneration.Control.GetStatusAsync(new StatusRequest
            {
                GenerationId = session.NewGenerationId.ToString(),
            });
            session.ReconcileActivation(status);
            if (session.State == HandoffLifecycleState.RecoveryRequired)
                throw new InvalidOperationException(session.FailureReason);
        }
        await CompleteActivationAsync(session);
    }

    private async Task CompleteActivationAsync(HandoffSession session)
    {
        registry.MarkActive(session.NewGenerationId);
        var oldGeneration = registry.Get(session.OldGenerationId);
        var command = Command(session, session.OldGenerationId.ToString());
        await oldGeneration.Control.ShutdownAsync(command);
        registry.Retire(session.OldGenerationId);
        if (session.State != HandoffLifecycleState.Committed) session.Complete();
        journal?.Record(session);
    }

    /// <summary>Rút Pending khỏi new, tăng ownership revision và reactivate old trước commit.</summary>
    public async Task RollbackAsync()
    {
        var session = RequireSession();
        if (session.ActivationCommittedAt is not null)
            throw new InvalidOperationException("A committed handoff cannot roll back.");
        var newGeneration = registry.Get(session.NewGenerationId);
        var oldGeneration = registry.Get(session.OldGenerationId);
        var command = Command(session, session.NewGenerationId.ToString());
        var withdrawn = await newGeneration.Control.WithdrawPendingAsync(command);
        var rollback = new HandoffRollbackService(registry.Exchanges);
        rollback.Rollback(session, withdrawn.Requests);
        if (session.State == HandoffLifecycleState.RecoveryRequired)
            throw new InvalidOperationException(session.FailureReason);

        command.GenerationId = session.OldGenerationId.ToString();
        await oldGeneration.Control.ReactivateAsync(command);
        registry.SetDispatchOwner(session.OldGenerationId);
        registry.SetIngress(session.OldGenerationId);
    }

    /// <summary>Đọc lease và counters hiện tại; Holding counts chỉ chứa metadata đã redact.</summary>
    public async Task<HandoffObservabilitySnapshot> GetObservabilityAsync()
    {
        var session = RequireSession();
        var oldStatus = await registry.Get(session.OldGenerationId).Control.GetStatusAsync(
            new StatusRequest { GenerationId = session.OldGenerationId.ToString() });
        var newStatus = await registry.Get(session.NewGenerationId).Control.GetStatusAsync(
            new StatusRequest { GenerationId = session.NewGenerationId.ToString() });
        if (registry.GetHoldingCapacity(session.NewGenerationId) is { } holding)
        {
            newStatus.HoldingRequestCount = holding.RequestCount;
            newStatus.HoldingBufferedBytes = holding.BufferedBytes;
        }
        return new HandoffObservabilitySnapshot(session.HandoffId, session.HandoffEpoch,
            session.State, registry.Current.Id, oldStatus, newStatus, session.FailureReason);
    }

    private HandoffSession RequireSession() =>
        _session ?? throw new InvalidOperationException("No handoff has been prepared.");

    private static HandoffCommand Command(HandoffSession session, string generationId) => new()
    {
        HandoffId = session.HandoffId.ToString(),
        HandoffEpoch = session.HandoffEpoch,
        GenerationId = generationId,
        CommandRevision = 1,
    };
}
