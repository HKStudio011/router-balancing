using RouterBalancing.Core.Engine;

namespace RouterBalancing.Core.Server;

/// <summary>Kestrel host của proxy — Start/Stop/Restart từ UI Settings.</summary>
public interface IProxyHost : IAsyncDisposable
{
    /// <summary>Port đang lắng nghe thực tế; null khi chưa chạy.</summary>
    int? Port { get; }

    bool IsRunning { get; }

    /// <summary>Phát khi IsRunning/Port đổi — UI cập nhật badge trạng thái.</summary>
    event Action? StateChanged;

    Task StartAsync(CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);

    /// <summary>UI detach mà không thay đổi Owner/keeper lifetime; legacy host dùng Stop semantics.</summary>
    Task DetachAsync() => StopAsync();

    /// <summary>Dừng rồi chạy lại — dùng sau khi đổi port setting.</summary>
    Task RestartAsync(CancellationToken cancellationToken = default);

    /// <summary>Snapshot id+model request còn trong queue — UI bù node trắng khi feed chưa có (spec trace §5.3).</summary>
    IReadOnlyList<QueuedTraceItem> QueuedSnapshot();

    /// <summary>Đọc queue mà không chặn Blazor dispatcher; legacy host có thể dùng implementation sync mặc định.</summary>
    Task<IReadOnlyList<QueuedTraceItem>> QueuedSnapshotAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(QueuedSnapshot());

    /// <summary>
    /// Huỷ request đang chờ trong queue — cùng nguồn sự thật với HTTP cancel endpoint
    /// (spec §5.1). Nút Huỷ trong RequestDetailModal gọi qua bridge này.
    /// </summary>
    /// <param name="id">Mã request cần huỷ.</param>
    /// <returns>Kết quả; <see cref="RequestCancelResult.NotRunning"/> khi host chưa chạy.</returns>
    RequestCancelResult CancelRequest(string id);

    /// <summary>Huỷ request qua async boundary để UI không phải sync-over-async.</summary>
    Task<RequestCancelResult> CancelRequestAsync(string id, CancellationToken cancellationToken = default) =>
        Task.FromResult(CancelRequest(id));

    /// <summary>
    /// Đọc info request còn trong queue (model + priority hiện tại) — nguồn sự thật
    /// để UI chỉ hiện nút Huỷ/đổi ưu tiên khi request thật sự đang chờ, và để render
    /// giá trị priority đang chọn. Null khi không còn trong queue (đã dispatch /
    /// không tồn tại) hoặc host chưa chạy.
    /// </summary>
    /// <param name="id">Mã request cần tra.</param>
    /// <returns>Info nếu còn trong queue; ngược lại <see langword="null"/>.</returns>
    QueuedRequestInfo? TryGetQueued(string id);

    /// <summary>Đọc một queued request qua async boundary.</summary>
    Task<QueuedRequestInfo?> TryGetQueuedAsync(string id, CancellationToken cancellationToken = default) =>
        Task.FromResult(TryGetQueued(id));

    /// <summary>
    /// Đổi priority request đang chờ — bridge qua <c>app.Services</c> cùng pattern
    /// <see cref="CancelRequest"/>; nguồn sự thật là <see cref="IRequestPriorityService"/>.
    /// </summary>
    /// <param name="id">Mã request cần đổi.</param>
    /// <param name="priority">Priority mới.</param>
    /// <returns>Kết quả; <see cref="RequestPriorityResult.NotRunning"/> khi host chưa chạy.</returns>
    RequestPriorityResult SetRequestPriority(string id, RequestPriority priority);

    /// <summary>Đổi priority qua async boundary.</summary>
    Task<RequestPriorityResult> SetRequestPriorityAsync(string id, RequestPriority priority,
        CancellationToken cancellationToken = default) => Task.FromResult(SetRequestPriority(id, priority));

    /// <summary>
    /// Tổng request đang phục vụ — luồng update hiển thị "còn N request" và poll tới
    /// khi drain xong trước khi ghi snapshot (spec §8).
    /// </summary>
    /// <returns>Số request in-flight; 0 khi host chưa chạy.</returns>
    int GetTotalInFlight();

    /// <summary>Đọc tổng in-flight qua async boundary.</summary>
    Task<int> GetTotalInFlightAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(GetTotalInFlight());

    /// <summary>
    /// Tổng công việc đang chờ — in-flight + response chưa finalize. Luồng update dùng giá trị
    /// này thay vì chỉ in-flight để UI hiển thị đúng số request còn xử lý (bao gồm response
    /// đang finalize mà execution slot đã release).
    /// </summary>
    /// <returns>Tổng pending work; 0 khi host chưa chạy.</returns>
    int GetTotalPendingWork();

    /// <summary>Đọc tổng pending work qua async boundary.</summary>
    Task<int> GetTotalPendingWorkAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(GetTotalPendingWork());

    /// <summary>
    /// Ghi snapshot request chưa dispatch xuống <c>queue-snapshot.json</c> — cầu nối để
    /// coordinator (MAUI) persist queue trước khi restart cài update; queue sống trong
    /// container DI của proxy nên MAUI không đọc được trực tiếp (spec §8).
    /// Coordinator chỉ gọi khi <see cref="IsRunning"/> — host chưa chạy không còn là
    /// <see langword="false"/> ở đây (spec §9.2: bỏ qua bước snapshot).
    /// </summary>
    /// <returns><see langword="true"/> khi ghi thành công; <see langword="false"/> khi ghi file thất bại (đã log Warn).</returns>
    Task<bool> TryWriteQueueSnapshotAsync();
}

/// <summary>Request còn trong queue — id + model để UI ghép node trace.</summary>
public sealed record QueuedTraceItem(string Id, string Model);

/// <summary>Request còn trong queue — id + model + priority hiện tại cho UI (nút ưu tiên trong modal chi tiết).</summary>
public sealed record QueuedRequestInfo(string Id, string Model, RequestPriority Priority);
