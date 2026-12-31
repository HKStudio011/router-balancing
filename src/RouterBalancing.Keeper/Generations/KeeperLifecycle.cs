using Grpc.Core;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Engine;
using RouterBalancing.Keeper.Requests;
using CoreRequestPriority = RouterBalancing.Core.Engine.RequestPriority;
using ContractRequestPriority = RouterBalancing.Contracts.Keeper.V1.RequestPriority;

namespace RouterBalancing.Keeper.Generations;

/// <summary>Lifecycle serialized của một Keeper generation.</summary>
public sealed class KeeperLifecycle
{
    private readonly IRequestQueue _queue;
    private readonly IExecutionList _executions;
    private readonly ResponseFinalizationTracker _responseTracker;
    private readonly KeeperDispatchGate _dispatchGate;
    private readonly object _sync = new();
    private string? _generationId;
    private string? _handoffId;
    private ulong _handoffEpoch;
    private ulong _commandRevision;
    private int _submissions;
    private DrainCertificate? _certificate;

    /// <summary>Tạo lifecycle với queue/execution, response tracker và dispatch fence.</summary>
    public KeeperLifecycle(IRequestQueue queue, IExecutionList executions,
        ResponseFinalizationTracker? responseTracker = null, KeeperDispatchGate? dispatchGate = null)
    {
        _queue = queue;
        _executions = executions;
        _responseTracker = responseTracker ?? new ResponseFinalizationTracker();
        _dispatchGate = dispatchGate ?? new KeeperDispatchGate(new DrainGate());
    }

    public GenerationStatus.Types.State State { get; private set; } = GenerationStatus.Types.State.Starting;
    public bool ReadyForIngress { get; private set; }
    public bool DispatchAllowed { get; private set; }

    /// <summary>Gắn runtime identity từ authenticated handshake.</summary>
    public void ConfigureIdentity(string generationId)
    {
        lock (_sync)
        {
            if (_generationId is not null && _generationId != generationId)
                throw new RpcException(new Status(StatusCode.PermissionDenied, "Generation identity mismatch."));
            _generationId ??= generationId;
        }
    }

    /// <summary>Candidate luôn bắt đầu HoldingStandby với dispatch fence.</summary>
    public void StartStandby()
    {
        lock (_sync)
        {
            State = GenerationStatus.Types.State.HoldingStandby;
            ReadyForIngress = true;
            DispatchAllowed = false;
            _dispatchGate.Hold();
        }
    }

    /// <summary>Cho phép initial standalone activation hoặc unit lifecycle trực tiếp.</summary>
    public void Activate() => SetActive();

    /// <summary>Đăng ký một submission trước validation/response production.</summary>
    public void BeginSubmission(string generationId)
    {
        lock (_sync)
        {
            ConfigureIdentity(generationId);
            if (State is not (GenerationStatus.Types.State.Active
                or GenerationStatus.Types.State.HoldingIngress
                or GenerationStatus.Types.State.DrainingIngress))
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Generation ingress is closed."));
            _submissions++;
        }
    }

    /// <summary>Đóng submission lease sau terminal/failure.</summary>
    public void EndSubmission()
    {
        lock (_sync)
        {
            if (_submissions <= 0) throw new InvalidOperationException("Submission lease underflow.");
            _submissions--;
        }
    }

    /// <summary>Mở ingress chỉ từ HoldingStandby.</summary>
    public Task<GenerationStatus> OpenIngress(HandoffCommand command)
    {
        lock (_sync)
        {
            RequireState(command, GenerationStatus.Types.State.HoldingStandby);
            Track(command);
            State = GenerationStatus.Types.State.HoldingIngress;
            ReadyForIngress = true;
            DispatchAllowed = false;
            _dispatchGate.Hold();
            return Task.FromResult(GetStatus(command.GenerationId));
        }
    }

    /// <summary>Đóng ingress old nhưng giữ dispatcher drain.</summary>
    public Task<GenerationStatus> CloseIngress(HandoffCommand command)
    {
        lock (_sync)
        {
            if (State == GenerationStatus.Types.State.Starting) SetActive();
            RequireState(command, GenerationStatus.Types.State.Active);
            Track(command);
            State = GenerationStatus.Types.State.DrainingIngress;
            ReadyForIngress = false;
            DispatchAllowed = true;
            _dispatchGate.Allow();
            return Task.FromResult(GetStatus(command.GenerationId));
        }
    }

    /// <summary>Activate new chỉ với certificate đúng handoff và command revision.</summary>
    public Task<GenerationStatus> Activate(ActivateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request.Command);
        ArgumentNullException.ThrowIfNull(request.OldDrainCertificate);
        lock (_sync)
        {
            if (State == GenerationStatus.Types.State.Active)
                return Task.FromResult(GetStatus(request.Command.GenerationId));
            RequireState(request.Command, GenerationStatus.Types.State.HoldingIngress);
            Track(request.Command);
            var certificate = request.OldDrainCertificate;
            if (certificate.HandoffId != request.Command.HandoffId
                || certificate.HandoffEpoch != request.Command.HandoffEpoch
                || certificate.SealedEpoch != request.Command.HandoffEpoch
                || request.ActivationRevision != request.Command.CommandRevision
                || !Guid.TryParse(certificate.GenerationId, out _))
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Drain certificate is invalid."));
            SetActive();
            return Task.FromResult(GetStatus(request.Command.GenerationId));
        }
    }

    /// <summary>Reactivate old trước commit, hoặc standalone initial generation.</summary>
    public Task<GenerationStatus> Reactivate(HandoffCommand command)
    {
        lock (_sync)
        {
            if (command.HandoffId != "standalone")
            {
                if (State is not (GenerationStatus.Types.State.DrainingIngress
                    or GenerationStatus.Types.State.Sealed))
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, "Old cannot reactivate now."));
                Track(command);
            }
            else
            {
                ConfigureIdentity(command.GenerationId);
            }
            SetActive();
            return Task.FromResult(GetStatus(command.GenerationId));
        }
    }

    /// <summary>Seal tại quiescent point gồm cả pre-fence submissions.</summary>
    public Task<SealResponse> TrySeal(HandoffCommand command)
    {
        lock (_sync)
        {
            if (State == GenerationStatus.Types.State.Sealed && _certificate is not null)
            {
                Track(command);
                return Task.FromResult(new SealResponse
                {
                    Sealed = true,
                    Certificate = _certificate.Clone(),
                    CurrentStatus = GetStatus(command.GenerationId),
                });
            }
            RequireState(command, GenerationStatus.Types.State.DrainingIngress);
            Track(command);
            var canSeal = _queue.Snapshot().Count == 0 && _executions.TotalInFlight == 0
                && _responseTracker.UnsettledCount == 0 && _submissions == 0;
            if (canSeal)
            {
                State = GenerationStatus.Types.State.Sealed;
                DispatchAllowed = false;
                _dispatchGate.Hold();
                _certificate = new DrainCertificate
                {
                    HandoffId = command.HandoffId,
                    HandoffEpoch = command.HandoffEpoch,
                    GenerationId = command.GenerationId,
                    SealedEpoch = command.HandoffEpoch,
                    CertificateRevision = command.CommandRevision,
                };
            }
            return Task.FromResult(new SealResponse
            {
                Sealed = canSeal,
                Certificate = canSeal ? _certificate!.Clone() : new DrainCertificate(),
                CurrentStatus = GetStatus(command.GenerationId),
            });
        }
    }

    /// <summary>Fence new rồi chờ submissions quiesce trước khi rút queue thật.</summary>
    /// <param name="command">Lệnh handoff yêu cầu rút pending.</param>
    /// <param name="pendingRequests">Registry request pending của generation.</param>
    /// <param name="cancellationToken">Token huỷ khi chờ submissions quiesce.</param>
    /// <param name="trace">Feed trace để phát event Canceled mang nguồn System tại điểm rút
    /// (spec 005 D3) — optional: caller không truyền (test) thì không phát event.</param>
    public async Task<WithdrawPendingResponse> WithdrawPending(HandoffCommand command,
        KeeperPendingRequestRegistry pendingRequests, CancellationToken cancellationToken = default,
        ITraceFeed? trace = null)
    {
        ArgumentNullException.ThrowIfNull(pendingRequests);
        lock (_sync)
        {
            RequireState(command, GenerationStatus.Types.State.HoldingIngress);
            Track(command);
            State = GenerationStatus.Types.State.Faulted;
            ReadyForIngress = false;
            DispatchAllowed = false;
            _dispatchGate.Hold();
        }
        while (CountSubmissions() > 0) await Task.Delay(10, cancellationToken);

        var snapshot = _queue.Snapshot();
        var validated = new List<(ProxyRequest Queued, RequestEnvelope Envelope)>(snapshot.Count);
        foreach (var queued in snapshot)
        {
            var envelope = pendingRequests.Get(queued.Id)
                ?? throw new RpcException(new Status(StatusCode.FailedPrecondition, "Unknown queued work."));
            if (queued.EverDispatched || envelope.EverDispatched)
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Dispatched work cannot withdraw."));
            envelope.Priority = queued.Priority switch
            {
                CoreRequestPriority.Highest => ContractRequestPriority.Highest,
                CoreRequestPriority.High => ContractRequestPriority.High,
                _ => ContractRequestPriority.Normal,
            };
            validated.Add((queued, envelope));
        }

        // Validate toàn bộ trước; queue commit là một critical section với Take/cancel nên
        // không bao giờ rút một phần batch khi item cuối không hợp lệ hoặc đã bị gỡ.
        if (!_queue.TryRemoveBatch(snapshot.Select(item => item.Id).ToArray(), out var removed))
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Queue changed during withdrawal."));
        var response = new WithdrawPendingResponse { WithdrawalRevision = command.CommandRevision };
        for (var index = 0; index < validated.Count; index++)
        {
            var (queued, envelope) = validated[index];
            pendingRequests.MarkWithdrawn(queued.Id);
            // Nguồn điểm phát (spec 005 D3): rút pending là System (shutdown/update handoff),
            // KHÔNG phải cancel của client/user. Publish TRƯỚC TrySetResult — TraceFeed FIFO
            // nên journal/monitor nhận System trước event H4; trường hợp client cũng ngắt đúng
            // lúc handoff (trường hợp mơ hồ) giữ System vì withdraw mới là điểm huỷ thật sự.
            trace?.Publish(new TraceEvent(queued.Id, TraceStage.Canceled, queued.Model,
                null, null, null, null, null, DateTimeOffset.Now,
                CancelSource: RequestCancelSource.System));
            removed[index].Completion.TrySetResult(new DispatchOutcome.Cancelled());
            response.Requests.Add(envelope);
        }
        return response;
    }

    /// <summary>Chỉ sealed/faulted generation mới được shutdown.</summary>
    public void EnsureCanShutdown()
    {
        lock (_sync)
        {
            if (State is not (GenerationStatus.Types.State.Sealed or GenerationStatus.Types.State.Faulted))
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Generation is not retired-ready."));
        }
    }

    /// <summary>Snapshot queue/execution/response theo lifecycle hiện tại.</summary>
    public GenerationStatus GetStatus(string generationId)
    {
        lock (_sync)
            return new GenerationStatus
            {
                GenerationId = generationId,
                State = State,
                ReadyForIngress = ReadyForIngress,
                DispatchAllowed = DispatchAllowed,
                PendingCount = _queue.Snapshot().Count,
                InFlightCount = _executions.TotalInFlight,
                UnsettledResponseCount = _responseTracker.UnsettledCount,
                SchedulerActivityCount = _submissions,
            };
    }

    private int CountSubmissions()
    {
        lock (_sync) return _submissions;
    }

    private void SetActive()
    {
        lock (_sync)
        {
            State = GenerationStatus.Types.State.Active;
            ReadyForIngress = true;
            DispatchAllowed = true;
            _dispatchGate.Allow();
        }
    }

    private void RequireState(HandoffCommand command, GenerationStatus.Types.State expected)
    {
        ConfigureIdentity(command.GenerationId);
        if (State != expected)
            throw new RpcException(new Status(StatusCode.FailedPrecondition,
                $"Command requires generation state {expected}."));
    }

    private void Track(HandoffCommand command)
    {
        if (_handoffId is not null && command.HandoffEpoch > _handoffEpoch
            && State == GenerationStatus.Types.State.Sealed)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition,
                "A sealed generation must reactivate before a newer handoff."));
        }
        if (_handoffId is null || command.HandoffEpoch > _handoffEpoch)
        {
            // Update kế tiếp là handoff mới, không phải replay của handoff trước đó.
            _handoffId = command.HandoffId;
            _handoffEpoch = command.HandoffEpoch;
            _commandRevision = command.CommandRevision;
            _certificate = null;
            return;
        }
        if (_handoffId != command.HandoffId || _handoffEpoch != command.HandoffEpoch
            || command.CommandRevision < _commandRevision)
            throw new RpcException(new Status(StatusCode.Aborted, "Stale handoff command."));
        _commandRevision = command.CommandRevision;
    }
}
