namespace RouterBalancing.Core.Engine;

/// <summary>
/// NGUỒN DUY NHẤT map vòng đời (trace event / record monitor) → trạng thái API Monitor
/// (spec 005 audit-truth-table.md §2 + D1/D10/D11). Cả <see cref="ApiMonitorStore"/>,
/// panel monitor lẫn modal chi tiết phải đi qua đây — không map inline rải rác.
/// </summary>
public static class LifecycleMapping
{
    /// <summary>
    /// Map event trace → trạng thái monitor theo bảng §2 audit (bản thuần, không ngữ cảnh):
    /// Received→Queued, DispatchStarted/Attempt→Running, Parked→Waiting (D1),
    /// Finished→Done/Error, Canceled→Cancelled.
    /// </summary>
    /// <returns>Trạng thái monitor; <see langword="null"/> khi stage lạ (tương lai) —
    /// caller giữ state hiện có, không suy đoán.</returns>
    public static ApiCallState? MonitorState(TraceEvent e) => e.Stage switch
    {
        TraceStage.Received => ApiCallState.Queued,
        TraceStage.DispatchStarted or TraceStage.Attempt => ApiCallState.Running,
        TraceStage.Parked => ApiCallState.Waiting,
        TraceStage.Finished => e.Success == true ? ApiCallState.Done : ApiCallState.Error,
        TraceStage.Canceled => ApiCallState.Cancelled,
        _ => null,
    };

    /// <summary>
    /// Map event kèm state hiện tại của record → trạng thái mới.
    /// Parked (D1) chỉ kéo về <see cref="ApiCallState.Waiting"/> khi request ĐÃ dispatch
    /// (đang Running): chưa từng dispatch (Queued) giữ Queued, đã terminal
    /// (Done/Error/Cancelled) không hồi sinh — park sau terminal là nhiễu out-of-order.
    /// Các stage khác map thuần như <see cref="MonitorState(TraceEvent)"/>.
    /// </summary>
    public static ApiCallState? MonitorState(TraceEvent e, ApiCallState current)
    {
        if (e.Stage == TraceStage.Parked && current != ApiCallState.Running)
            return current;
        return MonitorState(e);
    }

    /// <summary>
    /// Trạng thái hiển thị cho một record — <see langword="null"/> khi record đã bị evict
    /// khỏi ring (D10): UI hiển thị "không rõ", KHÔNG BAO GIỜ suy ra Running.
    /// </summary>
    public static ApiCallState? MonitorState(ApiCallRecord? record) => record?.State;
}
