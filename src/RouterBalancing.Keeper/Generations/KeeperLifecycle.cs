using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Engine;
using RouterBalancing.Keeper.Requests;
using Grpc.Core;

namespace RouterBalancing.Keeper.Generations;

/// <summary>Lifecycle của Keeper: standby/active/drain/seal trước khi retire.</summary>
public sealed class KeeperLifecycle
{
    private readonly IRequestQueue _queue;
    private readonly IExecutionList _executions;
    private readonly ResponseFinalizationTracker _responseTracker;
    private readonly KeeperDispatchGate _dispatchGate;

    /// <summary>Tạo lifecycle với queue/execution, response tracker và dispatch fence.</summary>
    public KeeperLifecycle(IRequestQueue queue, IExecutionList executions,
        ResponseFinalizationTracker? responseTracker = null, KeeperDispatchGate? dispatchGate = null)
    {
        _queue = queue;
        _executions = executions;
        _responseTracker = responseTracker ?? new ResponseFinalizationTracker();
        _dispatchGate = dispatchGate ?? new KeeperDispatchGate(new DrainGate());
    }

    /// <summary>Trạng thái hiện tại.</summary>
    public GenerationStatus.Types.State State { get; private set; } = GenerationStatus.Types.State.Starting;

    /// <summary>Đã sẵn sàng nhận ingress chưa.</summary>
    public bool ReadyForIngress { get; private set; }

    /// <summary>Có quyền dispatch hay không.</summary>
    public bool DispatchAllowed { get; private set; }

    /// <summary>Đưa generation vào HoldingStandby, chưa có dispatch authority.</summary>
    public void StartStandby()
    {
        State = GenerationStatus.Types.State.HoldingStandby;
        ReadyForIngress = true;
        DispatchAllowed = false;
        _dispatchGate.Hold();
    }

    /// <summary>Mở ingress ở Holding, vẫn không có dispatch authority.</summary>
    public Task<GenerationStatus> OpenIngress(HandoffCommand command)
    {
        State = GenerationStatus.Types.State.HoldingIngress;
        ReadyForIngress = true;
        DispatchAllowed = false;
        _dispatchGate.Hold();
        return Task.FromResult(GetStatus(command.GenerationId));
    }

    /// <summary>Đóng ingress của old generation nhưng vẫn drain queue hiện có.</summary>
    public Task<GenerationStatus> CloseIngress(HandoffCommand command)
    {
        State = GenerationStatus.Types.State.DrainingIngress;
        ReadyForIngress = false;
        DispatchAllowed = true;
        _dispatchGate.Allow();
        return Task.FromResult(GetStatus(command.GenerationId));
    }

    /// <summary>Cho phép generation phục vụ ở Active.</summary>
    public void Activate()
    {
        State = GenerationStatus.Types.State.Active;
        ReadyForIngress = true;
        DispatchAllowed = true;
        _dispatchGate.Allow();
    }

    /// <summary>Cho phép old generation quay lại Active khi rollback trước commit.</summary>
    public Task<GenerationStatus> Reactivate(HandoffCommand command)
    {
        Activate();
        return Task.FromResult(GetStatus(command.GenerationId));
    }

    /// <summary>
    /// Seal tại quiescent point: queue/execution/response/scheduler đều xong và ingress đã đóng.
    /// NotReady không thay đổi dispatcher nên old vẫn drain tiếp.
    /// </summary>
    public Task<SealResponse> TrySeal(HandoffCommand command)
    {
        var canSeal = State == GenerationStatus.Types.State.DrainingIngress
            && _queue.Snapshot().Count == 0
            && _executions.TotalInFlight == 0
            && _responseTracker.UnsettledCount == 0;
        if (canSeal)
        {
            State = GenerationStatus.Types.State.Sealed;
            DispatchAllowed = false;
            _dispatchGate.Hold();
        }

        return Task.FromResult(new SealResponse
        {
            Sealed = canSeal,
            Certificate = new DrainCertificate
            {
                HandoffId = command.HandoffId,
                HandoffEpoch = command.HandoffEpoch,
                GenerationId = command.GenerationId,
                SealedEpoch = command.HandoffEpoch,
                CertificateRevision = command.CommandRevision,
            },
            CurrentStatus = GetStatus(command.GenerationId),
        });
    }

    /// <summary>Fence new Holding và rút nguyên vẹn các request Pending chưa từng dispatch.</summary>
    public Task<WithdrawPendingResponse> WithdrawPending(HandoffCommand command,
        KeeperPendingRequestRegistry pendingRequests)
    {
        ArgumentNullException.ThrowIfNull(pendingRequests);
        if (State != GenerationStatus.Types.State.HoldingIngress)
            throw new RpcException(new Status(StatusCode.FailedPrecondition,
                "Only a Holding ingress generation can withdraw pending requests."));

        State = GenerationStatus.Types.State.Faulted;
        ReadyForIngress = false;
        DispatchAllowed = false;
        _dispatchGate.Hold();
        var snapshot = _queue.Snapshot();
        var envelopes = new List<RequestEnvelope>(snapshot.Count);
        foreach (var queued in snapshot)
        {
            var envelope = pendingRequests.Get(queued.Id);
            if (envelope is null || queued.EverDispatched || envelope.EverDispatched)
                throw new RpcException(new Status(StatusCode.FailedPrecondition,
                    "Withdrawal contains unknown or previously dispatched work."));
            envelopes.Add(envelope);
        }

        var response = new WithdrawPendingResponse { WithdrawalRevision = command.CommandRevision };
        foreach (var queued in snapshot)
        {
            if (!_queue.TryRemove(queued.Id, out var removed))
                throw new RpcException(new Status(StatusCode.FailedPrecondition,
                    "A queued request changed state during withdrawal."));
            pendingRequests.MarkWithdrawn(queued.Id);
            removed.Completion.TrySetResult(new DispatchOutcome.Cancelled());
            response.Requests.Add(envelopes.First(envelope => envelope.RequestId == queued.Id));
        }
        return Task.FromResult(response);
    }

    /// <summary>Snapshot queue/execution/response theo lifecycle hiện tại.</summary>
    public GenerationStatus GetStatus(string generationId) => new()
    {
        GenerationId = generationId,
        State = State,
        ReadyForIngress = ReadyForIngress,
        DispatchAllowed = DispatchAllowed,
        PendingCount = _queue.Snapshot().Count,
        InFlightCount = _executions.TotalInFlight,
        UnsettledResponseCount = _responseTracker.UnsettledCount,
        SchedulerActivityCount = 0,
        StatusRevision = 0,
    };
}
