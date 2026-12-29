namespace RouterBalancing.Core.Domain;

/// <summary>
/// Nguồn gây hủy request — metadata mang trên event terminal (spec 005, audit-truth-table §3 D3):
/// tách nguồn cancel ở mức metadata, KHÔNG tách ApiCallState (5 state + Waiting giữ nguyên).
/// Serialize theo số giữa các generation — KHÔNG chèn/xoá member giữa, chỉ append cuối.
/// Mapping journal: Client/UserApi/System → Cancelled; Upstream → Error (giữ semantics ErrorRate).
/// </summary>
public enum RequestCancelSource
{
    /// <summary>Client ngắt kết nối (RequestAborted khi chờ queue lẫn khi đang serve).</summary>
    Client = 1,

    /// <summary>Người dùng/API chủ đích hủy (nút Huỷ UI, POST /v1/requests/&#123;id&#125;/cancel).</summary>
    UserApi = 2,

    /// <summary>Hệ thống rút request (shutdown/update — KeeperLifecycle.WithdrawPending).</summary>
    System = 3,

    /// <summary>Hủy do lỗi upstream (stream chết mid-stream) — journal ghi Error, không phải Cancelled.</summary>
    Upstream = 4,
}
