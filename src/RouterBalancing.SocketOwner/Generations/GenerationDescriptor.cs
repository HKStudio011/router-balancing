namespace RouterBalancing.SocketOwner.Generations;

/// <summary>Trạng thái vòng đời của một Keeper generation.</summary>
public enum GenerationLifecycleState
{
    /// <summary>Đang khởi tạo.</summary>
    Starting,

    /// <summary>Đã sẵn sàng nhưng chưa nhận ingress.</summary>
    HoldingStandby,

    /// <summary>Đang nhận request mới nhưng chưa được dispatch.</summary>
    HoldingIngress,

    /// <summary>Đang phục vụ bình thường.</summary>
    Active,

    /// <summary>Không nhận request mới nhưng vẫn drain queue hiện có.</summary>
    DrainingIngress,

    /// <summary>Đã quiescent và bị fence khỏi mọi work mới.</summary>
    Sealed,

    /// <summary>Đã kết thúc vòng đời.</summary>
    Retired,

    /// <summary>Lỗi và không còn handoff authority.</summary>
    Faulted,
}

/// <summary>Trạng thái quan sát và authority của một Keeper generation.</summary>
public sealed class GenerationDescriptor
{
    /// <summary>Tạo generation ở trạng thái Starting, chưa có ingress/dispatch authority.</summary>
    public GenerationDescriptor(Guid generationId, string releaseId, Version protocolVersion, int processId)
    {
        ArgumentException.ThrowIfNullOrEmpty(releaseId);
        ArgumentNullException.ThrowIfNull(protocolVersion);
        if (generationId == Guid.Empty)
            throw new ArgumentException("Generation ID cannot be empty.", nameof(generationId));
        if (processId <= 0)
            throw new ArgumentOutOfRangeException(nameof(processId));

        GenerationId = generationId;
        ReleaseId = releaseId;
        ProtocolVersion = protocolVersion;
        ProcessId = processId;
    }

    /// <summary>Runtime identity duy nhất của generation.</summary>
    public Guid GenerationId { get; }

    /// <summary>Version/RID/package hash của immutable payload.</summary>
    public string ReleaseId { get; }

    /// <summary>Protocol version dùng negotiate compatibility.</summary>
    public Version ProtocolVersion { get; }

    /// <summary>PID hiện tại; không dùng như message identity duy nhất.</summary>
    public int ProcessId { get; }

    /// <summary>Trạng thái vòng đời hiện tại.</summary>
    public GenerationLifecycleState State { get; private set; } = GenerationLifecycleState.Starting;

    /// <summary>Số accepted/queued request, kể cả parked request đã dispatch.</summary>
    public int PendingCount { get; private set; }

    /// <summary>Số dispatched request chưa terminal.</summary>
    public int InFlightCount { get; private set; }

    /// <summary>Số response/final outcome còn phụ thuộc generation.</summary>
    public int UnsettledResponseCount { get; private set; }

    /// <summary>Số dispatch preparation/reservation/retry/requeue đang chạy.</summary>
    public int SchedulerActivityCount { get; private set; }

    /// <summary>Generation đã sẵn sàng nhận ingress chưa.</summary>
    public bool ReadyForIngress { get; private set; }

    /// <summary>Generation có dispatch lease hay không.</summary>
    public bool DispatchAllowed { get; private set; }

    /// <summary>Chỉ true khi mọi work counter đều bằng 0.</summary>
    public bool IsQuiescent => PendingCount == 0 && InFlightCount == 0
        && UnsettledResponseCount == 0 && SchedulerActivityCount == 0;

    /// <summary>Cập nhật snapshot các work counters.</summary>
    public void UpdateCounts(int pendingCount, int inFlightCount, int unsettledResponseCount,
        int schedulerActivityCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pendingCount);
        ArgumentOutOfRangeException.ThrowIfNegative(inFlightCount);
        ArgumentOutOfRangeException.ThrowIfNegative(unsettledResponseCount);
        ArgumentOutOfRangeException.ThrowIfNegative(schedulerActivityCount);

        PendingCount = pendingCount;
        InFlightCount = inFlightCount;
        UnsettledResponseCount = unsettledResponseCount;
        SchedulerActivityCount = schedulerActivityCount;
    }
}
