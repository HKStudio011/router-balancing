using System.Collections.Concurrent;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.SocketOwner.Generations;

namespace RouterBalancing.SocketOwner.Handoff;

/// <summary>Điều phối old/new generation qua prepare, ingress cutover, seal và activation.</summary>
public sealed class GenerationHandoffCoordinator(GenerationClientRegistry registry,
    HandoffJournal? journal = null, TimeSpan? barrierTimeout = null)
{
    private readonly SemaphoreSlim _handoffGate = new(1, 1);
    private readonly TimeSpan _barrierTimeout = barrierTimeout ?? TimeSpan.FromSeconds(30);
    private HandoffSession? _session;
    private ulong _epoch;
    private Task? _abortedCleanup;
    // Status thành công gần nhất mỗi generation — fallback khi GetStatus quá deadline 5s.
    private readonly ConcurrentDictionary<Guid, GenerationStatus> _statusCache = new();

    /// <summary>Session hiện tại, null khi chưa prepare.</summary>
    public HandoffSession? Current => _session;

    /// <summary>Finalize durable launch metadata trước khi Committed được publish.</summary>
    public Func<Task>? CommitFinalizer { get; set; }

    /// <summary>Ghi recovery terminal thay vì để launcher chờ vô hạn.</summary>
    public void RequireRecovery(string reason)
    {
        RequireSession().RequireRecovery(reason);
        journal?.Record(_session!);
    }

    /// <summary>Start và validate new generation ở Holding trước khi đổi ingress.</summary>
    public Task PrepareAsync(Guid oldGenerationId, Guid newGenerationId, string newPipeName,
        string? capability = null, string? releaseId = null, long? processStartedUtcTicks = null) =>
        RunSerializedAsync(() => PrepareCoreAsync(oldGenerationId, newGenerationId, newPipeName,
            capability, releaseId, processStartedUtcTicks));

    private async Task PrepareCoreAsync(Guid oldGenerationId, Guid newGenerationId, string newPipeName,
        string? capability, string? releaseId, long? processStartedUtcTicks)
    {
        if (_abortedCleanup is not null) await _abortedCleanup;
        if (_session is not null && _session.State is not (HandoffLifecycleState.Committed
            or HandoffLifecycleState.Aborted))
            throw new InvalidOperationException("Another handoff is already in progress.");

        await registry.RegisterAsync(newGenerationId, newPipeName, capability,
            releaseId, processStartedUtcTicks);
        _session = new HandoffSession(Guid.NewGuid(), ++_epoch, oldGenerationId, newGenerationId);
        // Session mới: cache status của session cũ không còn giá trị quan sát.
        _statusCache.Clear();
        _session.MarkReady();
    }

    /// <summary>Chuyển request mới sang new Holding; old tiếp tục drain.</summary>
    public async Task CutoverAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await RunSerializedAsync(() => CutoverCoreAsync(cancellationToken), cancellationToken);
        }
        catch (Grpc.Core.RpcException ex) when (cancellationToken.IsCancellationRequested
            && ex.StatusCode == Grpc.Core.StatusCode.Cancelled)
        {
            throw new OperationCanceledException("Handoff cutover was canceled.", ex, cancellationToken);
        }
    }

    private async Task CutoverCoreAsync(CancellationToken cancellationToken)
    {
        var session = RequireSession();
        var newGeneration = registry.Get(session.NewGenerationId);
        var oldGeneration = registry.Get(session.OldGenerationId);
        var command = Command(session, session.NewGenerationId.ToString());
        var status = await newGeneration.Control.OpenIngressAsync(command, cancellationToken: cancellationToken);
        if (status.State != GenerationStatus.Types.State.HoldingIngress
            || !status.ReadyForIngress || status.DispatchAllowed)
            throw new InvalidOperationException("New generation is not ready for Holding ingress.");
        registry.SetIngress(session.NewGenerationId, holding: true);
        // Đánh dấu cutover trước mọi wait/RPC tiếp theo để rollback luôn withdraw Holding requests.
        session.BeginIngressCutover();
        await WaitForSubmissionsAsync(session, session.OldGenerationId, cancellationToken);
        command.GenerationId = session.OldGenerationId.ToString();
        await oldGeneration.Control.CloseIngressAsync(command, cancellationToken: cancellationToken);
    }

    /// <summary>Seal old rồi commit dispatch lease cho new và retire old.</summary>
    public async Task ActivateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await RunSerializedAsync(() => ActivateCoreAsync(cancellationToken), cancellationToken);
        }
        catch (Grpc.Core.RpcException ex) when (cancellationToken.IsCancellationRequested
            && ex.StatusCode == Grpc.Core.StatusCode.Cancelled)
        {
            throw new OperationCanceledException("Handoff activation was canceled before commit.", ex, cancellationToken);
        }
    }

    private async Task ActivateCoreAsync(CancellationToken cancellationToken)
    {
        var session = RequireSession();
        var oldGeneration = registry.Get(session.OldGenerationId);
        var newGeneration = registry.Get(session.NewGenerationId);
        var command = Command(session, session.OldGenerationId.ToString());
        var seal = await oldGeneration.Control.TrySealAsync(command, cancellationToken: cancellationToken);
        if (!seal.Sealed)
            throw new InvalidOperationException(
                $"Old generation has not reached quiescence. " +
                $"Pending={seal.CurrentStatus.PendingCount} InFlight={seal.CurrentStatus.InFlightCount} " +
                $"Unsettled={seal.CurrentStatus.UnsettledResponseCount} Scheduler={seal.CurrentStatus.SchedulerActivityCount}");

        cancellationToken.ThrowIfCancellationRequested();
        session.BeginActivation(new DrainCertificate(
            Guid.Parse(seal.Certificate.HandoffId), seal.Certificate.HandoffEpoch,
            Guid.Parse(seal.Certificate.GenerationId), seal.Certificate.SealedEpoch,
            seal.Certificate.CertificateRevision));
        var newStatus = await newGeneration.Control.GetStatusAsync(new StatusRequest
        {
            GenerationId = session.NewGenerationId.ToString(),
        }, cancellationToken: cancellationToken);
        if (newStatus.State != GenerationStatus.Types.State.HoldingIngress
            || !newStatus.ReadyForIngress || newStatus.DispatchAllowed)
            throw new InvalidOperationException("New generation is no longer ready for activation.");
        await WaitForPublicWritersAsync(session, session.OldGenerationId, cancellationToken);
        Acknowledgement datasetDrain;
        try
        {
            datasetDrain = await oldGeneration.Control.DrainDatasetAsync(command,
                deadline: DateTime.UtcNow.Add(_barrierTimeout), cancellationToken: cancellationToken);
        }
        catch (Grpc.Core.RpcException ex) when (cancellationToken.IsCancellationRequested
            && ex.StatusCode == Grpc.Core.StatusCode.Cancelled)
        {
            throw;
        }
        catch (Grpc.Core.RpcException ex) when (ex.StatusCode == Grpc.Core.StatusCode.DeadlineExceeded)
        {
            RequireRecovery("Dataset drain timed out before new generation activation.");
            throw new InvalidOperationException(session.FailureReason, ex);
        }
        catch (Grpc.Core.RpcException ex)
        {
            RequireRecovery("Dataset drain failed before new generation activation.");
            throw new InvalidOperationException(session.FailureReason, ex);
        }
        if (!datasetDrain.Accepted)
        {
            RequireRecovery("Dataset writer retained pending records before new generation activation.");
            throw new InvalidOperationException(session.FailureReason);
        }
        cancellationToken.ThrowIfCancellationRequested();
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
            try
            {
                var status = await newGeneration.Control.GetStatusAsync(new StatusRequest
                {
                    GenerationId = session.NewGenerationId.ToString(),
                });
                session.ReconcileActivation(status);
            }
            catch (Grpc.Core.RpcException)
            {
                session.RequireRecovery("Activation committed but new status could not be confirmed.");
                journal?.Record(session);
                throw new InvalidOperationException(session.FailureReason);
            }
            if (session.State == HandoffLifecycleState.RecoveryRequired)
                throw new InvalidOperationException(session.FailureReason);
        }
        await CompleteActivationAsync(session);
    }

    private async Task CompleteActivationAsync(HandoffSession session)
    {
        registry.MarkActive(session.NewGenerationId);
        if (CommitFinalizer is not null) await CommitFinalizer();
        if (session.State != HandoffLifecycleState.Committed) session.Complete();
        journal?.Record(session);
        if (registry.Contains(session.OldGenerationId))
        {
            try
            {
                var oldGeneration = registry.Get(session.OldGenerationId);
                var command = Command(session, session.OldGenerationId.ToString());
                await oldGeneration.Control.ShutdownAsync(command);
            }
            catch (Grpc.Core.RpcException ex)
            {
                // Commit đã durable; cleanup lỗi không được mở lại rollback hoặc khóa update sau.
                Console.Error.WriteLine($"Old generation cleanup failed: {ex.Status.Detail}");
            }
            finally
            {
                registry.Retire(session.OldGenerationId);
            }
        }
    }

    /// <summary>Phục hồi forward từ committed journal; missing new luôn RecoveryRequired.</summary>
    public async Task RecoverAsync()
    {
        var latest = journal?.LoadLatest();
        if (latest?.ActivationCommittedAt is null || latest.Certificate is null) return;
        _epoch = Math.Max(_epoch, latest.HandoffEpoch);
        _session = new HandoffSession(latest.HandoffId, latest.HandoffEpoch,
            latest.OldGenerationId, latest.NewGenerationId);
        _session.RestoreCommittedActivation(latest.Certificate, latest.ActivationCommittedAt.Value);
        if (latest.State == HandoffLifecycleState.Committed.ToString())
        {
            // Runtime IDs cũ đã retire có chủ định; không revalidate chúng như missing activation.
            _session.Complete();
            return;
        }
        if (!registry.Contains(latest.NewGenerationId))
        {
            _session.RequireRecovery("Committed new generation is unavailable after restart.");
            return;
        }
        registry.SetDispatchOwner(latest.NewGenerationId);
        var status = await registry.Get(latest.NewGenerationId).Control.GetStatusAsync(
            new StatusRequest { GenerationId = latest.NewGenerationId.ToString() });
        _session.ReconcileActivation(status);
        if (_session.State == HandoffLifecycleState.Committed)
            await CompleteActivationAsync(_session);
    }

    /// <summary>Rút Pending khỏi new, tăng ownership revision và reactivate old trước commit.</summary>
    public Task RollbackAsync() => RunSerializedAsync(RollbackCoreAsync);

    private async Task RollbackCoreAsync()
    {
        var session = RequireSession();
        if (session.ActivationCommittedAt is not null)
            throw new InvalidOperationException("A committed handoff cannot roll back.");
        var newGeneration = registry.Get(session.NewGenerationId);
        var oldGeneration = registry.Get(session.OldGenerationId);
        var oldStatus = await oldGeneration.Control.GetStatusAsync(new StatusRequest
        {
            GenerationId = session.OldGenerationId.ToString(),
        });
        if (oldStatus.State != GenerationStatus.Types.State.Active)
        {
            var reactivate = Command(session, session.OldGenerationId.ToString());
            await oldGeneration.Control.ReactivateAsync(reactivate);
        }
        // Khôi phục authority trước mọi RPC tới candidate có thể đã chết.
        registry.SetDispatchOwner(session.OldGenerationId);
        registry.SetIngress(session.OldGenerationId);
        if (session.State == HandoffLifecycleState.Ready)
        {
            session.BeginRollback();
            session.CompleteRollback();
            _abortedCleanup = RetireAbortedAsync(session, newGeneration, null);
            return;
        }
        GenerationStatus newStatus;
        try
        {
            newStatus = await newGeneration.Control.GetStatusAsync(new StatusRequest
            {
                GenerationId = session.NewGenerationId.ToString(),
            });
        }
        catch (Grpc.Core.RpcException)
        {
            session.RequireRecovery("Candidate status is unknown after ingress cutover.");
            journal?.Record(session);
            _abortedCleanup = RetireAbortedAsync(session, newGeneration, null);
            throw;
        }
        if (newStatus.State == GenerationStatus.Types.State.HoldingIngress)
        {
            // Accepted có thể đã tới Owner nhưng chưa được consume xong; chờ submission lease
            // chuyển exchange sang Pending trước khi Keeper validate/rút toàn bộ batch.
            await WaitForSubmissionsAsync(session, session.NewGenerationId);
            var command = Command(session, session.NewGenerationId.ToString());
            var withdrawn = await WithdrawPendingAsync(session, newGeneration, command);
            var rollback = new HandoffRollbackService(registry.Exchanges);
            rollback.Rollback(session, withdrawn.Requests);
        }
        else
        {
            session.BeginRollback();
            session.CompleteRollback();
        }
        if (session.State == HandoffLifecycleState.RecoveryRequired)
        {
            journal?.Record(session);
            throw new InvalidOperationException(session.FailureReason);
        }
        _abortedCleanup = RetireAbortedAsync(session, newGeneration, newStatus.State);
    }

    /// <summary>Chờ public writers đã detach khỏi candidate trước khi process registry được retire.</summary>
    internal Task WaitForAbortedCleanupAsync() => _abortedCleanup ?? Task.CompletedTask;

    private async Task RetireAbortedAsync(HandoffSession session, GenerationClient newGeneration,
        GenerationStatus.Types.State? newState)
    {
        if (newState is null)
        {
            registry.Retire(session.NewGenerationId);
            return;
        }
        try
        {
            await WaitForPublicWritersAsync(session, session.NewGenerationId);
            var command = Command(session, session.NewGenerationId.ToString());
            await newGeneration.Control.ShutdownAsync(command);
        }
        catch (Grpc.Core.RpcException ex)
        {
            Console.Error.WriteLine($"Aborted generation cleanup failed: {ex.Status.Detail}");
        }
        // Timeout từ barrier phải propagate và giữ candidate cho recovery; chỉ retire sau detach
        // hoặc sau Shutdown RPC đã được xử lý theo nhánh cleanup hiện có.
        registry.Retire(session.NewGenerationId);
    }

    private async Task WaitForSubmissionsAsync(HandoffSession session, Guid generationId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var deadline = new CancellationTokenSource(_barrierTimeout);
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
            await registry.WaitForSubmissionsAsync(generationId, operation.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            RequireRecovery("Owner submission barrier timed out; recovery is required.");
            throw new InvalidOperationException(session.FailureReason, ex);
        }
    }

    private async Task WaitForPublicWritersAsync(HandoffSession session, Guid generationId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var deadline = new CancellationTokenSource(_barrierTimeout);
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
            await registry.WaitForPublicWritersAsync(generationId, operation.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            RequireRecovery("Public writer detach barrier timed out; recovery is required.");
            throw new InvalidOperationException(session.FailureReason, ex);
        }
    }

    private async Task<WithdrawPendingResponse> WithdrawPendingAsync(HandoffSession session,
        GenerationClient newGeneration, HandoffCommand command)
    {
        try
        {
            return await newGeneration.Control.WithdrawPendingAsync(command,
                deadline: DateTime.UtcNow.Add(_barrierTimeout));
        }
        catch (Grpc.Core.RpcException ex) when (ex.StatusCode == Grpc.Core.StatusCode.DeadlineExceeded)
        {
            RequireRecovery("Keeper withdrawal barrier timed out; recovery is required.");
            throw new InvalidOperationException(session.FailureReason, ex);
        }
    }

    /// <summary>Đọc lease và counters hiện tại; Holding counts chỉ chứa metadata đã redact.</summary>
    public async Task<HandoffObservabilitySnapshot> GetObservabilityAsync()
    {
        var session = RequireSession();
        var oldStatus = registry.Contains(session.OldGenerationId)
            ? await GetStatusWithCacheAsync(session.OldGenerationId)
            : new GenerationStatus
            {
                GenerationId = session.OldGenerationId.ToString(),
                State = GenerationStatus.Types.State.Retired,
                ReadyForIngress = false,
                DispatchAllowed = false,
            };
        var newStatus = registry.Contains(session.NewGenerationId)
            ? await GetStatusWithCacheAsync(session.NewGenerationId)
            : new GenerationStatus
            {
                GenerationId = session.NewGenerationId.ToString(),
                State = GenerationStatus.Types.State.Faulted,
                ReadyForIngress = false,
                DispatchAllowed = false,
            };
        if (registry.GetHoldingCapacity(session.NewGenerationId) is { } holding)
        {
            newStatus.HoldingRequestCount = holding.RequestCount;
            newStatus.HoldingBufferedBytes = holding.BufferedBytes;
        }
        return new HandoffObservabilitySnapshot(session.HandoffId, session.HandoffEpoch,
            session.State, registry.Current.Id, oldStatus, newStatus, session.FailureReason);
    }

    // Deadline 5s/lần Keeper: một Keeper kẹt không được treo poll observability của updater vô
    // hạn (production 2027-01-02 — GetHandoff treo vì gRPC GetStatus không deadline).
    private static readonly TimeSpan ObservabilityStatusTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// GetStatus có deadline; timeout → status cache gần nhất thành công (huỷ call treo để không
    /// dồn RPC). Chưa có cache → để exception propagate, không tổng hợp state giả.
    /// </summary>
    private async Task<GenerationStatus> GetStatusWithCacheAsync(Guid generationId)
    {
        using var deadline = new CancellationTokenSource();
        var call = registry.Get(generationId).Control.GetStatusAsync(
            new StatusRequest { GenerationId = generationId.ToString() }, cancellationToken: deadline.Token)
            .ResponseAsync;
        try
        {
            var status = await call.WaitAsync(ObservabilityStatusTimeout);
            _statusCache[generationId] = status;
            return status;
        }
        catch (TimeoutException)
        {
            deadline.Cancel();
            // Clone: caller còn ghi Holding counts lên status — không được đổi cache entry.
            if (_statusCache.TryGetValue(generationId, out var cached)) return cached.Clone();
            throw;
        }
    }

    private async Task RunSerializedAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await _handoffGate.WaitAsync(cancellationToken);
        try { await action(); }
        finally { _handoffGate.Release(); }
    }

    private async Task RunSerializedAsync(Func<Task> action)
    {
        await _handoffGate.WaitAsync();
        try { await action(); }
        finally { _handoffGate.Release(); }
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
