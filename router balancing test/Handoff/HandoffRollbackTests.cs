using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.SocketOwner.Handoff;
using RouterBalancing.SocketOwner.Requests;

namespace router_balancing_test.Handoff;

/// <summary>Kiểm tra controlled rollback, fencing và forward reconciliation.</summary>
public sealed class HandoffRollbackTests
{
    [Fact]
    public void ControlledRollback_ReassignsPendingRequestAndPreservesAdmissionOrder()
    {
        var (session, registry, exchange) = CreatePendingExchange();
        exchange.StartInternalAttempt();
        exchange.Accept(isStream: false);
        var service = new HandoffRollbackService(registry);

        service.Rollback(session, [Envelope(exchange)]);

        Assert.Equal(session.OldGenerationId, exchange.GenerationId);
        Assert.Equal(1UL, exchange.OwnershipRevision);
        Assert.Equal(42UL, exchange.AdmissionOrder);
        Assert.Equal(ClientExchangeState.Submitting, exchange.State);
        Assert.Equal(HandoffLifecycleState.Aborted, session.State);
    }

    [Fact]
    public void DispatchedQueueResidentRequest_IsQuarantinedInsteadOfReplayed()
    {
        var (session, registry, exchange) = CreatePendingExchange();
        exchange.StartInternalAttempt();
        exchange.Accept(isStream: true);
        exchange.MarkDispatched();
        exchange.MarkParked();
        var service = new HandoffRollbackService(registry);

        service.Rollback(session, [Envelope(exchange)]);

        Assert.Equal(session.NewGenerationId, exchange.GenerationId);
        Assert.True(exchange.EverDispatched);
        Assert.Equal(HandoffLifecycleState.RecoveryRequired, session.State);
    }

    [Fact]
    public void StaleOwnershipRevision_FromBeforeABA_IsRejectedWithoutMutation()
    {
        var (session, registry, exchange) = CreatePendingExchange();
        exchange.StartInternalAttempt();
        exchange.Accept(isStream: false);
        exchange.BeginReassign(session.OldGenerationId);
        exchange.StartInternalAttempt();
        exchange.Accept(isStream: false);
        exchange.BeginReassign(session.NewGenerationId);
        exchange.StartInternalAttempt();
        exchange.Accept(isStream: false);
        var stale = Envelope(exchange);
        stale.OwnershipRevision = 0;
        var service = new HandoffRollbackService(registry);

        service.Rollback(session, [stale]);

        Assert.Equal(session.NewGenerationId, exchange.GenerationId);
        Assert.Equal(2UL, exchange.OwnershipRevision);
        Assert.Equal(HandoffLifecycleState.RecoveryRequired, session.State);
    }

    [Fact]
    public void UnknownWithdrawnRequest_QuarantinesWholeBatchWithoutPartialReplay()
    {
        var (session, registry, exchange) = CreatePendingExchange();
        exchange.StartInternalAttempt();
        exchange.Accept(isStream: false);
        var unknown = Envelope(exchange);
        unknown.RequestId = "unknown";
        var service = new HandoffRollbackService(registry);

        service.Rollback(session, [Envelope(exchange), unknown]);

        Assert.Equal(session.NewGenerationId, exchange.GenerationId);
        Assert.Equal(ClientExchangeState.Pending, exchange.State);
        Assert.Equal(HandoffLifecycleState.RecoveryRequired, session.State);
    }

    [Fact]
    public void ActivationCommitWinsRollbackRace()
    {
        var (session, registry, exchange) = CreatePendingExchange();
        session.BeginActivation(Certificate(session));
        session.CommitActivation();
        var service = new HandoffRollbackService(registry);

        Assert.Throws<InvalidOperationException>(() => service.Rollback(session, [Envelope(exchange)]));
        Assert.Equal(session.NewGenerationId, exchange.GenerationId);
        Assert.Equal(HandoffLifecycleState.Completing, session.State);
    }

    [Fact]
    public void MissingActivationAcknowledgement_ActiveNewGenerationReconcilesForward()
    {
        var (session, _, _) = CreatePendingExchange();
        session.BeginActivation(Certificate(session));
        session.CommitActivation();

        session.ReconcileActivation(new GenerationStatus
        {
            GenerationId = session.NewGenerationId.ToString(),
            State = GenerationStatus.Types.State.Active,
            DispatchAllowed = true,
        });

        Assert.Equal(HandoffLifecycleState.Committed, session.State);
    }

    private static (HandoffSession Session, ClientExchangeRegistry Registry, ClientExchange Exchange)
        CreatePendingExchange()
    {
        var oldGenerationId = Guid.NewGuid();
        var newGenerationId = Guid.NewGuid();
        var session = new HandoffSession(Guid.NewGuid(), 7, oldGenerationId, newGenerationId);
        session.MarkReady();
        session.BeginIngressCutover();
        var exchange = new ClientExchange("req-1", newGenerationId, ProxyEndpoint.Chat, [1, 2, 3],
            RequestPriority.High, admissionOrder: 42, DateTimeOffset.UtcNow);
        var registry = new ClientExchangeRegistry();
        registry.Register(exchange);
        return (session, registry, exchange);
    }

    private static RequestEnvelope Envelope(ClientExchange exchange) => new()
    {
        ProtocolMajor = 1,
        RequestId = exchange.RequestId,
        GenerationId = exchange.GenerationId.ToString(),
        OwnershipRevision = exchange.OwnershipRevision,
        InternalAttempt = exchange.InternalAttempt,
        Endpoint = exchange.Endpoint,
        Priority = exchange.Priority,
        AdmissionOrder = exchange.AdmissionOrder,
        EverDispatched = exchange.EverDispatched,
    };

    private static RouterBalancing.SocketOwner.Handoff.DrainCertificate Certificate(HandoffSession session) =>
        new(session.HandoffId, session.HandoffEpoch, session.OldGenerationId, 7, 1);
}
