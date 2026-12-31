using RouterBalancing.Core.Domain;

namespace RouterBalancing.Core.Engine;

/// <inheritdoc cref="IRequestCancelService"/>
/// <param name="queue">Queue request đang chờ dispatch — chỉ huỷ được khi còn đứng trong đây.</param>
/// <param name="executions">Danh sách request đang phục vụ — phân biệt 409 vs 404.</param>
/// <param name="trace">Feed trace để phát event Canceled mang nguồn UserApi tại điểm huỷ
/// thành công (spec 005 D3) — optional để test cũ dựng service không cần feed.</param>
public sealed class RequestCancelService(IRequestQueue queue, IExecutionList executions,
    ITraceFeed? trace = null)
    : IRequestCancelService
{
    /// <inheritdoc/>
    public RequestCancelResult Cancel(string id)
    {
        // TryRemove atomic với Take của dispatcher — ai gỡ được thì thắng,
        // thua nghĩa là request đã bị dispatch (đang phục vụ) hoặc không tồn tại
        if (queue.TryRemove(id, out var removed))
        {
            // Nguồn điểm phát (spec 005 D3): publish TRƯỚC TrySetResult — TraceFeed giao
            // event FIFO nên journal/monitor nhận nguồn UserApi trước event terminal H4
            // (H4 không biết nguồn cancel từ control API, chỉ có fallback); writer ghi
            // dòng terminal ở event ĐẦU TIÊN nên nguồn điểm phát thắng H4-fallback.
            trace?.Publish(new TraceEvent(id, TraceStage.Canceled, removed.Model,
                null, null, null, null, null, DateTimeOffset.Now,
                CancelSource: RequestCancelSource.UserApi));
            removed.Completion.TrySetResult(new DispatchOutcome.Cancelled());
            return RequestCancelResult.Cancelled;
        }

        return executions.Contains(id) ? RequestCancelResult.NotCancellable : RequestCancelResult.NotFound;
    }
}
