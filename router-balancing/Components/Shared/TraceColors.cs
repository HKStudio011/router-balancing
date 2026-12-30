using RouterBalancing.Core.Engine;

namespace router_balancing.Components.Shared;

/// <summary>
/// Bảng màu dot dùng chung cho Live Trace và API Monitor — một nguồn sự thật
/// cho class CSS màu (<c>trace-dot--*</c>), tránh 2 component đổi màu lệch nhau.
/// </summary>
internal static class TraceColors
{
    /// <summary>
    /// Màu dot theo vòng đời trace — spec G2: trắng/xanh/đỏ/vàng/xanh lá
    /// (Received→trắng, DispatchStarted/Attempt→xanh dương, Canceled→vàng,
    /// Finished→xanh lá khi thành công, đỏ khi thất bại).
    /// </summary>
    /// <param name="stage">Stage hiện tại của node.</param>
    /// <param name="success">
    /// Kết quả của node — chỉ có ý nghĩa khi <paramref name="stage"/> là
    /// <see cref="TraceStage.Finished"/>, các stage khác bỏ qua.
    /// </param>
    /// <returns>Class CSS màu dot.</returns>
    public static string ForStage(TraceStage stage, bool? success) => stage switch
    {
        TraceStage.Received => "trace-dot--white",
        TraceStage.DispatchStarted or TraceStage.Attempt => "trace-dot--blue",
        TraceStage.Canceled => "trace-dot--yellow",
        TraceStage.Finished => success == false ? "trace-dot--red" : "trace-dot--green",
        // Parked: dot trắng như Received — khác biệt thể hiện qua ring vàng (spec §3.2)
        TraceStage.Parked => "trace-dot--white",
        _ => "trace-dot--white",
    };

    /// <summary>
    /// Màu dot theo trạng thái record API Monitor — bảng màu khớp legend Live Trace:
    /// Queued→trắng, Running→xanh dương, Done→xanh lá, Error→đỏ, Cancelled→vàng.
    /// </summary>
    /// <param name="state">Trạng thái record cần hiển thị.</param>
    /// <returns>Class CSS màu dot.</returns>
    public static string ForState(ApiCallState state) => state switch
    {
        ApiCallState.Queued => "trace-dot--white",
        ApiCallState.Running => "trace-dot--blue",
        ApiCallState.Done => "trace-dot--green",
        ApiCallState.Error => "trace-dot--red",
        ApiCallState.Cancelled => "trace-dot--yellow",
        // Waiting (chờ slot, spec 005 D1): dot trắng + ring vàng đứt — cùng visual marker
        // Parked trên Live Trace, phân biệt với Queued trắng trơn mà không thêm màu mới
        ApiCallState.Waiting => "trace-dot--white trace-dot--park",
        _ => "trace-dot--white",
    };

    /// <summary>
    /// Màu dot cho một record monitor — trạng thái CHỈ qua mapping trung tâm
    /// <see cref="LifecycleMapping.MonitorState(ApiCallRecord?)"/> (spec 005 D10: UI không
    /// tự map); record từ <c>Store.Snapshot()</c> luôn còn trong ring nên fallback
    /// <see cref="ApiCallRecord.State"/> chỉ là phòng hờ type-system, không phải suy đoán.
    /// </summary>
    public static string ForState(ApiCallRecord record) =>
        ForState(LifecycleMapping.MonitorState(record) ?? record.State);
}
