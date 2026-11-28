using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Engine;

namespace RouterBalancing.Keeper.Generations;

/// <summary>Lifecycle skeleton của Keeper: standby/active trước khi thêm full handoff states.</summary>
public sealed class KeeperLifecycle(IRequestQueue queue, IExecutionList executions)
{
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
    }

    /// <summary>Cho phép generation phục vụ ở Active.</summary>
    public void Activate()
    {
        State = GenerationStatus.Types.State.Active;
        ReadyForIngress = true;
        DispatchAllowed = true;
    }

    /// <summary>Snapshot queue/execution theo lifecycle hiện tại.</summary>
    public GenerationStatus GetStatus(string generationId) => new()
    {
        GenerationId = generationId,
        State = State,
        ReadyForIngress = ReadyForIngress,
        DispatchAllowed = DispatchAllowed,
        PendingCount = queue.Snapshot().Count,
        InFlightCount = executions.TotalInFlight,
        UnsettledResponseCount = executions.TotalInFlight,
        SchedulerActivityCount = 0,
        StatusRevision = 0,
    };
}
