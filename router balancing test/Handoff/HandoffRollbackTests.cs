using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.Core.Engine;
using RouterBalancing.Keeper.Generations;
using RouterBalancing.Keeper.Requests;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.Handoff;
using RouterBalancing.Core.Update;
using RouterBalancing.SocketOwner.Requests;
using CoreEngine = RouterBalancing.Core.Engine;
using KeeperContracts = RouterBalancing.Contracts.Keeper.V1;
using router_balancing_test.Keeper;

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

    [Fact]
    public async Task WithdrawPending_ReturnsOnlyNeverDispatchedEnvelopeAndFencesSource()
    {
        using var db = new TestDb();
        var queue = new RequestQueue();
        var lifecycle = new KeeperLifecycle(queue, new ExecutionList(db.CreateFactory()));
        lifecycle.StartStandby();
        await lifecycle.OpenIngress(Command("new"));
        var queued = new ProxyRequest("req-1", CoreEngine.RequestPriority.High, "m1", [1],
            new DefaultHttpContext()) { AdmissionOrder = 42 };
        queue.Enqueue(queued);
        var pending = new KeeperPendingRequestRegistry();
        pending.Register(Envelope("req-1", "new", 42));

        var withdrawn = await lifecycle.WithdrawPending(Command("new"), pending);

        Assert.Single(withdrawn.Requests);
        Assert.Equal(42UL, withdrawn.Requests[0].AdmissionOrder);
        Assert.Empty(queue.Snapshot());
        Assert.False(lifecycle.DispatchAllowed);
        Assert.Equal(GenerationStatus.Types.State.Faulted, lifecycle.State);
        Assert.True(queued.Completion.Task.IsCompleted);
    }

    [Fact]
    public async Task WithdrawPending_SubmissionNeverEnds_HonorsCancellationWithoutQueueMutation()
    {
        using var db = new TestDb();
        var queue = new RequestQueue();
        var lifecycle = new KeeperLifecycle(queue, new ExecutionList(db.CreateFactory()));
        lifecycle.StartStandby();
        await lifecycle.OpenIngress(Command("new"));
        var queued = new ProxyRequest("req-1", CoreEngine.RequestPriority.Normal, "m1", [1],
            new DefaultHttpContext());
        queue.Enqueue(queued);
        var pending = new KeeperPendingRequestRegistry();
        pending.Register(Envelope("req-1", "new", 42));
        lifecycle.BeginSubmission("new");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                lifecycle.WithdrawPending(Command("new"), pending, cancellation.Token));

            Assert.Single(queue.Snapshot());
            Assert.False(queued.Completion.Task.IsCompleted);
        }
        finally
        {
            lifecycle.EndSubmission();
        }
    }

    [Fact]
    public async Task WithdrawPending_DispatchedParkedRequest_FailsClosedWithoutReplay()
    {
        using var db = new TestDb();
        var queue = new RequestQueue();
        var lifecycle = new KeeperLifecycle(queue, new ExecutionList(db.CreateFactory()));
        lifecycle.StartStandby();
        await lifecycle.OpenIngress(Command("new"));
        var queued = new ProxyRequest("req-1", CoreEngine.RequestPriority.Normal, "m1", [1],
            new DefaultHttpContext()) { AdmissionOrder = 42 };
        queued.MarkDispatched();
        queued.MarkParked();
        queue.Enqueue(queued);
        var pending = new KeeperPendingRequestRegistry();
        pending.Register(Envelope("req-1", "new", 42));

        var error = await Assert.ThrowsAsync<RpcException>(() =>
            lifecycle.WithdrawPending(Command("new"), pending));

        Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
        Assert.Single(queue.Snapshot());
        Assert.False(lifecycle.DispatchAllowed);
    }

    [Fact]
    public async Task WithdrawPending_SecondUnknown_DoesNotRemoveOrCancelPrefix()
    {
        using var db = new TestDb();
        var queue = new RequestQueue();
        var lifecycle = new KeeperLifecycle(queue, new ExecutionList(db.CreateFactory()));
        lifecycle.StartStandby();
        await lifecycle.OpenIngress(Command("new"));
        var first = new ProxyRequest("req-1", CoreEngine.RequestPriority.Normal, "m1", [1],
            new DefaultHttpContext());
        var second = new ProxyRequest("req-2", CoreEngine.RequestPriority.Normal, "m1", [1],
            new DefaultHttpContext());
        queue.Enqueue(first);
        queue.Enqueue(second);
        var pending = new KeeperPendingRequestRegistry();
        pending.Register(Envelope("req-1", "new", 1));

        var error = await Assert.ThrowsAsync<RpcException>(() =>
            lifecycle.WithdrawPending(Command("new"), pending));

        Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
        Assert.Equal(2, queue.Snapshot().Count);
        Assert.False(first.Completion.Task.IsCompleted);
        Assert.False(second.Completion.Task.IsCompleted);
        Assert.False(pending.ConsumeWithdrawal("req-1"));
    }

    [Fact]
    public async Task WithdrawPending_SecondDispatched_DoesNotRemoveOrCancelPrefix()
    {
        using var db = new TestDb();
        var queue = new RequestQueue();
        var lifecycle = new KeeperLifecycle(queue, new ExecutionList(db.CreateFactory()));
        lifecycle.StartStandby();
        await lifecycle.OpenIngress(Command("new"));
        var first = new ProxyRequest("req-1", CoreEngine.RequestPriority.Normal, "m1", [1],
            new DefaultHttpContext());
        var second = new ProxyRequest("req-2", CoreEngine.RequestPriority.Normal, "m1", [1],
            new DefaultHttpContext());
        second.MarkDispatched();
        queue.Enqueue(first);
        queue.Enqueue(second);
        var pending = new KeeperPendingRequestRegistry();
        pending.Register(Envelope("req-1", "new", 1));
        pending.Register(Envelope("req-2", "new", 2));

        var error = await Assert.ThrowsAsync<RpcException>(() =>
            lifecycle.WithdrawPending(Command("new"), pending));

        Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
        Assert.Equal(2, queue.Snapshot().Count);
        Assert.False(first.Completion.Task.IsCompleted);
        Assert.False(second.Completion.Task.IsCompleted);
        Assert.False(pending.ConsumeWithdrawal("req-1"));
    }

    [Fact]
    public async Task WithdrawPending_SecondAlreadyCancelled_DoesNotRemoveOrCancelPrefix()
    {
        using var db = new TestDb();
        var queue = new CancelDuringWithdrawalQueue();
        var lifecycle = new KeeperLifecycle(queue, new ExecutionList(db.CreateFactory()));
        lifecycle.StartStandby();
        await lifecycle.OpenIngress(Command("new"));
        var first = new ProxyRequest("req-1", CoreEngine.RequestPriority.Normal, "m1", [1],
            new DefaultHttpContext());
        var second = new ProxyRequest("req-2", CoreEngine.RequestPriority.Normal, "m1", [1],
            new DefaultHttpContext());
        queue.Enqueue(first);
        queue.Enqueue(second);
        var pending = new KeeperPendingRequestRegistry();
        pending.Register(Envelope("req-1", "new", 1));
        pending.Register(Envelope("req-2", "new", 2));

        var error = await Assert.ThrowsAsync<RpcException>(() =>
            lifecycle.WithdrawPending(Command("new"), pending));

        Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
        Assert.Single(queue.Snapshot());
        Assert.Same(first, queue.Snapshot()[0]);
        Assert.False(first.Completion.Task.IsCompleted);
        Assert.False(pending.ConsumeWithdrawal("req-1"));
    }

    [Fact]
    public void QueueMerge_UsesOriginalAdmissionOrderWithinSamePriority()
    {
        var queue = new RequestQueue();
        var olderAdmission = new ProxyRequest("returned", CoreEngine.RequestPriority.Normal, "m1", [1],
            new DefaultHttpContext()) { AdmissionOrder = 10 };
        var laterAdmission = new ProxyRequest("existing", CoreEngine.RequestPriority.Normal, "m1", [1],
            new DefaultHttpContext()) { AdmissionOrder = 20 };

        queue.Enqueue(laterAdmission);
        queue.Enqueue(olderAdmission);

        Assert.Equal(["returned", "existing"], queue.Snapshot().Select(request => request.Id).ToArray());
    }

    [Fact]
    public async Task Rollback_WhenOwnerSubmissionOpen_WaitsBeforeWithdrawal()
    {
        await using var fixture = new router_balancing_test.Processes.HandoffProcessFixture(
            new GatedUpstream(), new GatedUpstream());
        await fixture.StartAsync();
        await fixture.Coordinator.CutoverAsync();
        var admission = fixture.Registry.Admit(0);
        var rollback = fixture.Coordinator.RollbackAsync();
        await Task.Delay(100);

        Assert.False(rollback.IsCompleted);

        admission.MarkSubmissionCompleted();
        await rollback.WaitAsync(TimeSpan.FromSeconds(2));
        admission.Dispose();
    }

    [Fact]
    public async Task Rollback_WhenOwnerSubmissionNeverEnds_TimesOutWithDurableRecovery()
    {
        await using var fixture = new router_balancing_test.Processes.HandoffProcessFixture(
            new GatedUpstream(), new GatedUpstream(), barrierTimeout: TimeSpan.FromMilliseconds(50));
        await fixture.StartAsync();
        await fixture.Coordinator.CutoverAsync();
        using var admission = fixture.Registry.Admit(0);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.RollbackAsync().WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.Equal(HandoffLifecycleState.RecoveryRequired, fixture.Coordinator.Current!.State);
        Assert.Contains("RecoveryRequired", await File.ReadAllTextAsync(fixture.HandoffJournalPath));
    }

    [Fact]
    public async Task RetireAborted_WhenPublicWriterNeverDetaches_TimesOutWithoutRetiringCandidate()
    {
        await using var fixture = new router_balancing_test.Processes.HandoffProcessFixture(
            new GatedUpstream(), new GatedUpstream(), barrierTimeout: TimeSpan.FromMilliseconds(50));
        await fixture.StartAsync();
        await fixture.Coordinator.CutoverAsync();
        using var admission = fixture.Registry.Admit(0);
        admission.MarkSubmissionCompleted();
        await fixture.Coordinator.RollbackAsync();
        using var processes = new GenerationProcessRegistry();
        var updates = new GenerationUpdateService(fixture.Registry, fixture.Coordinator, processes);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            updates.RetireAbortedAsync(fixture.NewGenerationId).WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.Equal(HandoffLifecycleState.RecoveryRequired, fixture.Coordinator.Current!.State);
        Assert.Contains("RecoveryRequired", await File.ReadAllTextAsync(fixture.HandoffJournalPath));
        Assert.True(fixture.Registry.Contains(fixture.NewGenerationId));
    }

    [Fact]
    public async Task RetireAborted_WhenPublicWriterOpen_WaitsForDetachedCleanup()
    {
        await using var fixture = new router_balancing_test.Processes.HandoffProcessFixture(
            new GatedUpstream(), new GatedUpstream());
        await fixture.StartAsync();
        await fixture.Coordinator.CutoverAsync();
        var admission = fixture.Registry.Admit(0);
        admission.MarkSubmissionCompleted();
        await fixture.Coordinator.RollbackAsync();
        using var processes = new GenerationProcessRegistry();
        var updates = new GenerationUpdateService(fixture.Registry, fixture.Coordinator, processes);
        var launch = GenerationProcessSupervisor.CreateLaunch(fixture.NewGenerationId, Path.GetTempPath());
        launch.StartInfo.FileName = "pwsh";
        launch.StartInfo.ArgumentList.Clear();
        launch.StartInfo.ArgumentList.Add("-NoProfile");
        launch.StartInfo.ArgumentList.Add("-Command");
        launch.StartInfo.ArgumentList.Add("Start-Sleep -Seconds 30");
        using var running = await GenerationProcessSupervisor.StartAsync(launch);
        using var process = Process.GetProcessById(running.ProcessId);
        processes.Register(running);
        var retire = updates.RetireAbortedAsync(fixture.NewGenerationId);
        try
        {
            await Task.Delay(100);

            Assert.False(retire.IsCompleted);
            Assert.False(process.HasExited);
        }
        finally
        {
            admission.Dispose();
            await retire.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(process.HasExited);
    }

    [Fact]
    public async Task RunHandoff_WhenRollbackRpcFails_RequiresRecoveryAndFaultsCompletion()
    {
        await using var fixture = new router_balancing_test.Processes.HandoffProcessFixture(
            new GatedUpstream(), new GatedUpstream(), failNewActivationAck: true);
        await fixture.StartAsync();
        using var processes = new GenerationProcessRegistry();
        var progress = new UpdateProgressReporter();
        var updates = new GenerationUpdateService(fixture.Registry, fixture.Coordinator, processes,
            progress: progress);
        fixture.Registry.Get(fixture.OldGenerationId).Channel.Dispose();
        var handoff = fixture.Coordinator.Current!;
        var run = (Task)typeof(GenerationUpdateService).GetMethod("RunHandoffAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(updates,
            [fixture.OldGenerationId, fixture.NewGenerationId, handoff,
                new PrepareHandoffRequest(), CancellationToken.None])!;

        await Assert.ThrowsAsync<InvalidOperationException>(() => run);
        Assert.Equal(HandoffLifecycleState.RecoveryRequired, fixture.Coordinator.Current!.State);
        Assert.Contains("RecoveryRequired", await File.ReadAllTextAsync(fixture.HandoffJournalPath));
        Assert.Contains("Rollback", progress.Events.Select(entry => entry.Phase));
    }

    [Fact]
    public async Task Rollback_UnknownWithdrawal_PersistsRecoveryRequiredBeforeThrow()
    {
        await using var fixture = new router_balancing_test.Processes.HandoffProcessFixture(
            new GatedUpstream(), new GatedUpstream(), unknownWithdrawal: true);
        await fixture.StartAsync();
        await fixture.Coordinator.CutoverAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Coordinator.RollbackAsync());

        Assert.Equal(HandoffLifecycleState.RecoveryRequired, fixture.Coordinator.Current!.State);
        Assert.True(File.Exists(fixture.HandoffJournalPath), "RecoveryRequired must be durable before rollback throws.");
        Assert.Contains("RecoveryRequired", await File.ReadAllTextAsync(fixture.HandoffJournalPath));
    }

    [Fact]
    public async Task ControlledRollback_RealProcess_CompletesOnOriginalPublicResponse()
    {
        var oldUpstream = new GatedUpstream();
        var newUpstream = new GatedUpstream();
        await using var fixture = new router_balancing_test.Processes.HandoffProcessFixture(
            oldUpstream, newUpstream);
        await fixture.StartAsync();
        await fixture.Coordinator.CutoverAsync();
        var response = await fixture.StreamClient.SendAsync(new HttpRequestMessage(HttpMethod.Post,
            "/v1/chat/completions")
        {
            Content = new StringContent(
                "{\"model\":\"m1\",\"messages\":[{\"role\":\"user\"}],\"stream\":true}",
                System.Text.Encoding.UTF8, "application/json"),
        }, HttpCompletionOption.ResponseHeadersRead);

        try
        {
            await fixture.Coordinator.RollbackAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException)
        {
            var status = await fixture.Registry.Get(fixture.NewGenerationId).Control.GetStatusAsync(
                new StatusRequest { GenerationId = fixture.NewGenerationId.ToString() });
            throw new TimeoutException($"Rollback did not complete: {status}");
        }
        oldUpstream.Release();
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("{\"x\":1}", body);
        Assert.Equal(1, oldUpstream.Calls);
        Assert.Equal(0, newUpstream.Calls);
        Assert.Equal(HandoffLifecycleState.Aborted, fixture.Coordinator.Current!.State);
    }

    [Fact]
    public async Task CutoverCancellation_WithHoldingRequest_CompletesOnOldGeneration()
    {
        var oldUpstream = new GatedUpstream();
        var newUpstream = new GatedUpstream();
        await using var fixture = new Processes.HandoffProcessFixture(oldUpstream, newUpstream);
        await fixture.StartAsync();
        using var oldAdmission = fixture.Registry.Admit(0);
        using var cancellation = new CancellationTokenSource();
        var cutover = fixture.Coordinator.CutoverAsync(cancellation.Token);
        for (var attempt = 0; attempt < 100 && fixture.Registry.Ingress.Id != fixture.NewGenerationId; attempt++)
            await Task.Delay(10);
        Assert.Equal(fixture.NewGenerationId, fixture.Registry.Ingress.Id);
        using var response = await fixture.StreamClient.SendAsync(new HttpRequestMessage(HttpMethod.Post,
            "/v1/chat/completions")
        {
            Content = new StringContent("{\"model\":\"m1\",\"messages\":[{\"role\":\"user\"}],\"stream\":true}",
                System.Text.Encoding.UTF8, "application/json"),
        }, HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(10));

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cutover.WaitAsync(TimeSpan.FromSeconds(2)));
        await fixture.Coordinator.RollbackAsync().WaitAsync(TimeSpan.FromSeconds(10));
        oldAdmission.Dispose();
        oldUpstream.Release();
        var body = await response.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains("{\"x\":1}", body);
        Assert.Equal(1, oldUpstream.Calls);
        Assert.Equal(0, newUpstream.Calls);
        Assert.Equal(fixture.OldGenerationId, fixture.Registry.Current.Id);
        Assert.Equal(fixture.OldGenerationId, fixture.Registry.Ingress.Id);
    }

    [Fact]
    public async Task RollbackSnapshot_WhenWriterHeld_WaitsForCleanup()
    {
        await using var fixture = new Processes.HandoffProcessFixture(new GatedUpstream(), new GatedUpstream());
        await fixture.StartAsync();
        await fixture.Coordinator.CutoverAsync();
        using var newAdmission = fixture.Registry.Admit(0);
        Assert.Equal(fixture.NewGenerationId, newAdmission.Generation.Id);
        newAdmission.MarkSubmissionCompleted();
        await fixture.Coordinator.RollbackAsync().WaitAsync(TimeSpan.FromSeconds(10));
        using var processes = new GenerationProcessRegistry();
        var updates = new GenerationUpdateService(fixture.Registry, fixture.Coordinator, processes);

        var snapshot = updates.WaitForRollbackCleanupIfAbortedAsync(
            fixture.Coordinator.Current!.HandoffId, fixture.NewGenerationId);
        await Task.Delay(50);
        Assert.False(snapshot.IsCompleted);
        newAdmission.Dispose();
        await Task.Delay(100);
        await snapshot;
        Assert.False(fixture.Registry.Contains(fixture.NewGenerationId));
    }

    [Fact]
    public async Task RollbackSnapshot_OlderHandoff_DoesNotRetireNewerCandidate()
    {
        await using var fixture = new Processes.HandoffProcessFixture(new GatedUpstream(), new GatedUpstream());
        await fixture.StartAsync();
        await fixture.Coordinator.CutoverAsync();
        await fixture.Coordinator.RollbackAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var handoffA = fixture.Coordinator.Current!;
        var nextGeneration = Guid.NewGuid();
        var nextPipe = Guid.NewGuid().ToString("N");
        await fixture.StartAdditionalKeeperAsync(nextPipe, new GatedUpstream());
        await fixture.Coordinator.PrepareAsync(fixture.OldGenerationId, nextGeneration, nextPipe);
        var directory = Directory.CreateTempSubdirectory("rb-old-snapshot-");
        using var processes = new GenerationProcessRegistry();
        var launch = GenerationProcessSupervisor.CreateLaunch(nextGeneration, directory.FullName);
        launch.StartInfo.FileName = "pwsh";
        launch.StartInfo.ArgumentList.Clear();
        launch.StartInfo.ArgumentList.Add("-NoProfile");
        launch.StartInfo.ArgumentList.Add("-Command");
        launch.StartInfo.ArgumentList.Add("while ($true) { Start-Sleep -Seconds 1 }");
        var running = await GenerationProcessSupervisor.StartAsync(launch);
        processes.Register(running);
        var updates = new GenerationUpdateService(fixture.Registry, fixture.Coordinator, processes);
        try
        {
            await updates.WaitForRollbackCleanupIfAbortedAsync(handoffA.HandoffId, handoffA.NewGenerationId);

            Assert.True(processes.Contains(nextGeneration, running.ProcessId, running.StartedUtcTicks));
            using var process = Process.GetProcessById(running.ProcessId);
            Assert.False(process.HasExited);
        }
        finally
        {
            await processes.RetireAllAsync();
            if (Directory.Exists(directory.FullName)) Directory.Delete(directory.FullName, recursive: true);
        }
    }

    private sealed class CancelDuringWithdrawalQueue : IRequestQueue
    {
        private readonly RequestQueue _inner = new();
        public event Action? Changed { add => _inner.Changed += value; remove => _inner.Changed -= value; }
        public bool Enqueue(ProxyRequest request) => _inner.Enqueue(request);
        public bool Peek([NotNullWhen(true)] out ProxyRequest? request) => _inner.Peek(out request);
        public bool Take(string id, [NotNullWhen(true)] out ProxyRequest? request) => _inner.Take(id, out request);
        public bool TryRemove(string id, [NotNullWhen(true)] out ProxyRequest? request) => id == "req-2"
            ? _inner.TryRemove("missing", out request)
            : _inner.TryRemove(id, out request);
        public bool TryRemoveBatch(IReadOnlyList<string> ids, out IReadOnlyList<ProxyRequest> removed)
        {
            // req-2 bị cancel sau Snapshot nhưng trước batch commit; batch phải giữ nguyên req-1.
            _ = _inner.TryRemove("req-2", out _);
            return _inner.TryRemoveBatch(ids, out removed);
        }
        public bool SetPriority(string id, CoreEngine.RequestPriority priority) =>
            _inner.SetPriority(id, priority);
        public bool Contains(string id) => _inner.Contains(id);
        public IReadOnlyList<ProxyRequest> Snapshot() => _inner.Snapshot();
    }

    private static HandoffCommand Command(string generation) => new()
    {
        HandoffId = "handoff-1",
        HandoffEpoch = 7,
        GenerationId = generation,
        CommandRevision = 1,
    };

    private static RequestEnvelope Envelope(string requestId, string generation, ulong admissionOrder) => new()
    {
        ProtocolMajor = 1,
        RequestId = requestId,
        GenerationId = generation,
        InternalAttempt = 1,
        Endpoint = KeeperContracts.ProxyEndpoint.Chat,
        Priority = KeeperContracts.RequestPriority.Normal,
        AdmissionOrder = admissionOrder,
    };

    private static (HandoffSession Session, ClientExchangeRegistry Registry, ClientExchange Exchange)
        CreatePendingExchange()
    {
        var oldGenerationId = Guid.NewGuid();
        var newGenerationId = Guid.NewGuid();
        var session = new HandoffSession(Guid.NewGuid(), 7, oldGenerationId, newGenerationId);
        session.MarkReady();
        session.BeginIngressCutover();
        var exchange = new ClientExchange("req-1", newGenerationId, KeeperContracts.ProxyEndpoint.Chat, [1, 2, 3],
            KeeperContracts.RequestPriority.High, admissionOrder: 42, DateTimeOffset.UtcNow);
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
