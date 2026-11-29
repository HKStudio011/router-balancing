using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.SocketOwner.Requests;

/// <summary>Trạng thái vòng đời của một request do Socket Owner theo dõi.</summary>
public enum ClientExchangeState
{
    /// <summary>Đang submit/validate tại Keeper.</summary>
    Submitting,

    /// <summary>Đã được chấp nhận và đang trong queue.</summary>
    Pending,

    /// <summary>Đã dispatch và đang thực thi.</summary>
    InFlight,

    /// <summary>Đang hoàn tất response về Socket Owner.</summary>
    Finalizing,

    /// <summary>Đang chuyển ownership, không generation nào được dispatch.</summary>
    Transferring,

    /// <summary>Đã hoàn thành.</summary>
    Completed,

    /// <summary>Đã kết thúc với lỗi.</summary>
    Failed,

    /// <summary>Đã bị hủy.</summary>
    Cancelled,
}

/// <summary>
/// Bản ghi ghép public request với generation sở hữu. Request identity và admission order
/// được giữ nguyên khi chuyển generation; dispatch history không bao giờ bị đặt lại.
/// </summary>
public sealed class ClientExchange
{
    private readonly object _sync = new();
    private TaskCompletionSource _reassigned = NewReassignmentSignal();

    /// <summary>Tạo exchange ở trạng thái Submitting với ownership revision đầu tiên.</summary>
    public ClientExchange(string requestId, Guid generationId, ProxyEndpoint endpoint, byte[] body,
        RequestPriority priority, ulong admissionOrder, DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrEmpty(requestId);
        ArgumentNullException.ThrowIfNull(body);
        if (generationId == Guid.Empty)
            throw new ArgumentException("Generation ID cannot be empty.", nameof(generationId));

        RequestId = requestId;
        GenerationId = generationId;
        Endpoint = endpoint;
        Body = body;
        Priority = priority;
        AdmissionOrder = admissionOrder;
        CreatedAt = createdAt;
    }

    /// <summary>Danh tính request bất biến.</summary>
    public string RequestId { get; }

    /// <summary>Generation hiện sở hữu request.</summary>
    public Guid GenerationId { get; private set; }

    /// <summary>Revision chống stale/ABA message khi ownership đổi.</summary>
    public ulong OwnershipRevision { get; private set; }

    /// <summary>Số lần gọi Execute tới Keeper.</summary>
    public uint InternalAttempt { get; private set; }

    /// <summary>Protocol endpoint của request.</summary>
    public ProxyEndpoint Endpoint { get; }

    /// <summary>Body đã buffer để forward hoặc reassign an toàn.</summary>
    public byte[] Body { get; }

    /// <summary>Mức ưu tiên hiện tại.</summary>
    public RequestPriority Priority { get; private set; }

    /// <summary>Thứ tự nhận request dùng khi merge queue sau rollback.</summary>
    public ulong AdmissionOrder { get; }

    /// <summary>Public headers được allowlist, cần giữ nguyên khi controlled rollback submit lại.</summary>
    public IDictionary<string, string> PublicHeaders { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Chế độ stream sau khi Keeper validate; null khi chưa biết.</summary>
    public bool? IsStream { get; private set; }

    /// <summary>Trạng thái vòng đời hiện tại.</summary>
    public ClientExchangeState State { get; private set; } = ClientExchangeState.Submitting;

    /// <summary>Đã từng dispatch hay chưa; chỉ đổi từ false sang true.</summary>
    public bool EverDispatched { get; private set; }

    /// <summary>Public response đã commit header hay chưa.</summary>
    public bool PublicResponseStarted { get; private set; }

    /// <summary>Client key ID sau xác thực, không chứa secret.</summary>
    public long? ClientKeyId { get; private set; }

    /// <summary>Thời điểm nhận request ban đầu.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>Đánh dấu Keeper đã validate và enqueue request.</summary>
    public void Accept(bool isStream)
    {
        EnsureState(ClientExchangeState.Submitting);
        IsStream = isStream;
        State = ClientExchangeState.Pending;
    }

    /// <summary>Đánh dấu first dispatch commit; các lần park sau không xoá lịch sử này.</summary>
    public void MarkDispatched()
    {
        EnsureState(ClientExchangeState.Pending);
        EverDispatched = true;
        State = ClientExchangeState.InFlight;
    }

    /// <summary>Đưa request đã dispatch về queue mà không reset EverDispatched.</summary>
    public void MarkParked()
    {
        EnsureState(ClientExchangeState.InFlight);
        State = ClientExchangeState.Pending;
    }

    /// <summary>Cập nhật priority sau khi generation sở hữu xác nhận queue mutation.</summary>
    public void UpdatePriority(RequestPriority priority)
    {
        if (priority is not (RequestPriority.Normal or RequestPriority.High or RequestPriority.Highest))
            throw new ArgumentOutOfRangeException(nameof(priority));
        Priority = priority;
    }

    /// <summary>Ghi nhận public response đã bắt đầu.</summary>
    public void MarkResponseStarted() => PublicResponseStarted = true;

    /// <summary>
    /// Chuyển một request chưa từng dispatch sang generation mới. Revision tăng để message
    /// từ ownership cũ không thể tác động request sau reassignment.
    /// </summary>
    public void BeginReassign(Guid targetGenerationId)
    {
        if (targetGenerationId == Guid.Empty)
            throw new ArgumentException("Target generation ID cannot be empty.", nameof(targetGenerationId));
        if (State != ClientExchangeState.Pending || EverDispatched)
            throw new InvalidOperationException("Only a pending, never-dispatched request can be reassigned.");

        lock (_sync)
        {
            GenerationId = targetGenerationId;
            checked { OwnershipRevision++; }
            State = ClientExchangeState.Transferring;
        }
    }

    /// <summary>Tăng transport attempt cho lần Execute mới.</summary>
    public void StartInternalAttempt()
    {
        TaskCompletionSource? completed = null;
        lock (_sync)
        {
            if (State != ClientExchangeState.Submitting && State != ClientExchangeState.Transferring)
                throw new InvalidOperationException("A new internal attempt requires a submitting or transferring request.");

            var wasTransferring = State == ClientExchangeState.Transferring;
            checked { InternalAttempt++; }
            State = ClientExchangeState.Submitting;
            if (wasTransferring)
            {
                completed = _reassigned;
                _reassigned = NewReassignmentSignal();
            }
        }
        completed?.TrySetResult();
    }

    /// <summary>Chờ ownership revision đổi; return ngay nếu rollback đã commit trước khi waiter đăng ký.</summary>
    public Task WaitForReassignmentAsync(ulong previousRevision, CancellationToken cancellationToken)
    {
        lock (_sync)
            return OwnershipRevision != previousRevision
                ? Task.CompletedTask
                : _reassigned.Task.WaitAsync(cancellationToken);
    }

    private static TaskCompletionSource NewReassignmentSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void EnsureState(ClientExchangeState expected)
    {
        if (State != expected)
            throw new InvalidOperationException($"Expected state {expected}, actual state {State}.");
    }
}
