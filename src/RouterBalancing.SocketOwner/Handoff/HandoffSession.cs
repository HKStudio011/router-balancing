namespace RouterBalancing.SocketOwner.Handoff;

/// <summary>Trạng thái của một phiên chuyển generation.</summary>
public enum HandoffLifecycleState
{
    /// <summary>Đang chuẩn bị new generation.</summary>
    Preparing,

    /// <summary>New generation đã sẵn sàng nhận ingress.</summary>
    Ready,

    /// <summary>New giữ ingress còn old đang drain.</summary>
    DrainingOld,

    /// <summary>Old đã seal nhưng activation chưa commit.</summary>
    Activating,

    /// <summary>Activation đã commit, đang dọn old.</summary>
    Completing,

    /// <summary>Handoff hoàn tất.</summary>
    Committed,

    /// <summary>Đang rollback trước activation commit.</summary>
    RollingBack,

    /// <summary>Đã hủy handoff.</summary>
    Aborted,

    /// <summary>Cần recovery bảo thủ, không được replay suy đoán.</summary>
    RecoveryRequired,

    /// <summary>Handoff thất bại.</summary>
    Faulted,
}

/// <summary>Trạng thái chuyển quyền dispatch giữa hai generation.</summary>
public sealed class HandoffSession
{
    /// <summary>Tạo handoff ở trạng thái Preparing.</summary>
    public HandoffSession(Guid handoffId, ulong handoffEpoch, Guid oldGenerationId, Guid newGenerationId)
    {
        if (handoffId == Guid.Empty)
            throw new ArgumentException("Handoff ID cannot be empty.", nameof(handoffId));
        if (handoffEpoch == 0)
            throw new ArgumentOutOfRangeException(nameof(handoffEpoch));
        if (oldGenerationId == Guid.Empty || newGenerationId == Guid.Empty || oldGenerationId == newGenerationId)
            throw new ArgumentException("Old and new generations must be non-empty and different.");

        HandoffId = handoffId;
        HandoffEpoch = handoffEpoch;
        OldGenerationId = oldGenerationId;
        NewGenerationId = newGenerationId;
    }

    /// <summary>Danh tính duy nhất của handoff.</summary>
    public Guid HandoffId { get; }

    /// <summary>Epoch fence control message từ handoff cũ.</summary>
    public ulong HandoffEpoch { get; }

    /// <summary>Dispatch owner ban đầu.</summary>
    public Guid OldGenerationId { get; }

    /// <summary>Generation dự kiến nhận quyền dispatch.</summary>
    public Guid NewGenerationId { get; }

    /// <summary>Trạng thái hiện tại.</summary>
    public HandoffLifecycleState State { get; private set; } = HandoffLifecycleState.Preparing;

    /// <summary>Certificate chứng minh old đã quiescent.</summary>
    public DrainCertificate? DrainCertificate { get; private set; }

    /// <summary>Thời điểm activation commit; null nếu chưa commit.</summary>
    public DateTimeOffset? ActivationCommittedAt { get; private set; }

    /// <summary>Lý do lỗi đã redact, không chứa secret/body.</summary>
    public string? FailureReason { get; private set; }

    /// <summary>Đánh dấu new đã sẵn sàng cho ingress cutover.</summary>
    public void MarkReady()
    {
        EnsureState(HandoffLifecycleState.Preparing);
        State = HandoffLifecycleState.Ready;
    }

    /// <summary>Chuyển new ingress sang Holding và old sang drain.</summary>
    public void BeginIngressCutover()
    {
        EnsureState(HandoffLifecycleState.Ready);
        State = HandoffLifecycleState.DrainingOld;
    }

    /// <summary>Ghi nhận certificate đúng handoff trước activation.</summary>
    public void BeginActivation(DrainCertificate certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        EnsureState(HandoffLifecycleState.DrainingOld);
        if (certificate.HandoffId != HandoffId || certificate.HandoffEpoch != HandoffEpoch
            || certificate.GenerationId != OldGenerationId)
        {
            throw new InvalidOperationException("Drain certificate does not match this handoff.");
        }

        DrainCertificate = certificate;
        State = HandoffLifecycleState.Activating;
    }

    /// <summary>Commit activation sau khi old đã có certificate hợp lệ.</summary>
    public void CommitActivation()
    {
        EnsureState(HandoffLifecycleState.Activating);
        if (DrainCertificate is null)
            throw new InvalidOperationException("Activation requires a drain certificate.");

        ActivationCommittedAt = DateTimeOffset.UtcNow;
        State = HandoffLifecycleState.Completing;
    }

    /// <summary>Hoàn tất handoff sau khi old generation đã retire.</summary>
    public void Complete()
    {
        EnsureState(HandoffLifecycleState.Completing);
        State = HandoffLifecycleState.Committed;
    }

    /// <summary>Bắt đầu rollback chỉ khi activation chưa commit.</summary>
    public void BeginRollback()
    {
        if (ActivationCommittedAt is not null)
            throw new InvalidOperationException("A committed handoff cannot roll back to the old generation.");

        State = HandoffLifecycleState.RollingBack;
    }

    private void EnsureState(HandoffLifecycleState expected)
    {
        if (State != expected)
            throw new InvalidOperationException($"Expected state {expected}, actual state {State}.");
    }
}
