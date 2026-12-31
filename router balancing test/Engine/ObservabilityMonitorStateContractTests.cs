using RouterBalancing.Core.Engine;

namespace router_balancing_test.Engine;

/// <summary>
/// CONTRACT mục tiêu cho T006/T007 (spec 005 — audit-truth-table.md D1/D10/D11):
/// 1. Request park chờ slot → API Monitor phải là <c>ApiCallState.Waiting</c>, KHÔNG phải
///    Running (FR-003/SC-002) — hôm nay Parked giữ nguyên state cũ nên request từng
///    DispatchStarted treo "Running" khi đang chờ slot (RED chủ đích).
/// 2. Mapping trung tâm <c>LifecycleMapping</c>: một nguồn event/record → trạng thái
///    monitor cho cả ApiMonitorPanel lẫn RequestDetailModal (FR-006). Record đã bị
///    evict khỏi ring → null → UI hiển thị "không rõ", không bao giờ Running.
/// Các test tham chiếu contract CHƯA tồn tại → không compile = RED chủ đích cho T006.
/// </summary>
public class ObservabilityMonitorStateContractTests
{
    private readonly NullLog _log = new();
    private readonly TraceFeed _feed;
    private readonly ManualTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly ApiMonitorStore _store;

    public ObservabilityMonitorStateContractTests()
    {
        _feed = new TraceFeed(_log);
        _store = new ApiMonitorStore(_feed, _log, _time);
    }

    private DateTimeOffset Now => _time.GetUtcNow();

    private static TraceEvent Ev(string id, TraceStage stage, DateTimeOffset at) =>
        new(id, stage, "combo-alias", null, null, null, null, null, at);

    private static ApiCallRecord Record(string id, ApiCallState state) =>
        new(id, "m", DateTimeOffset.UtcNow, state,
            FirstTokenAt: null, CompletedAt: null, Status: null, Success: null, FailureKind: null,
            PromptTokens: null, CompletionTokens: null, Combo: null, Provider: null, Account: null,
            Mode: null, PromptBody: null, ResponseBody: null, ErrorBody: null);

    [Fact]
    public void Request_ParkedWhileWaitingForSlot_MonitorStateIsWaiting_NotRunning()
    {
        // Chuỗi thật của dispatcher: Received → DispatchStarted (chọn route) → TryEnter Full → Parked
        var t0 = Now;
        _feed.Publish(Ev("r1", TraceStage.Received, t0));
        _feed.Publish(Ev("r1", TraceStage.DispatchStarted, t0.AddSeconds(1)));
        _feed.Publish(Ev("r1", TraceStage.Parked, t0.AddSeconds(2)));

        var record = _store.Find("r1");
        Assert.NotNull(record);
        // FR-003: chờ slot KHÔNG được hiển thị "đang thực thi"
        Assert.Equal(ApiCallState.Waiting, record!.State);
    }

    [Fact]
    public void Request_ReceivedOnly_MonitorStateIsQueued()
    {
        _feed.Publish(Ev("r1", TraceStage.Received, Now));
        Assert.Equal(ApiCallState.Queued, _store.Find("r1")!.State);
    }

    [Fact]
    public void Parked_ThenRedispatch_Attempt_MonitorStateReturnsToRunning()
    {
        // Waiting không phải terminal: request được dispatch lại khi có slot → Running trở lại
        var t0 = Now;
        _feed.Publish(Ev("r1", TraceStage.Received, t0));
        _feed.Publish(Ev("r1", TraceStage.DispatchStarted, t0.AddSeconds(1)));
        _feed.Publish(Ev("r1", TraceStage.Parked, t0.AddSeconds(2)));
        _feed.Publish(Ev("r1", TraceStage.Attempt, t0.AddSeconds(3)));

        Assert.Equal(ApiCallState.Running, _store.Find("r1")!.State);
    }

    [Fact]
    public void LifecycleMapping_FromEvent_MapsEveryStagePerAuditTruthTable()
    {
        // Mapping trung tâm T006 — bảng §2 audit-truth-table.md
        var t0 = Now;
        Assert.Equal(ApiCallState.Queued,
            LifecycleMapping.MonitorState(Ev("r", TraceStage.Received, t0)));
        Assert.Equal(ApiCallState.Running,
            LifecycleMapping.MonitorState(Ev("r", TraceStage.DispatchStarted, t0)));
        Assert.Equal(ApiCallState.Running,
            LifecycleMapping.MonitorState(Ev("r", TraceStage.Attempt, t0)));
        Assert.Equal(ApiCallState.Waiting,
            LifecycleMapping.MonitorState(Ev("r", TraceStage.Parked, t0)));
        Assert.Equal(ApiCallState.Done,
            LifecycleMapping.MonitorState(new TraceEvent("r", TraceStage.Finished, "m", null,
                null, 200, true, null, t0)));
        Assert.Equal(ApiCallState.Error,
            LifecycleMapping.MonitorState(new TraceEvent("r", TraceStage.Finished, "m", null,
                null, 500, false, null, t0)));
        Assert.Equal(ApiCallState.Cancelled,
            LifecycleMapping.MonitorState(Ev("r", TraceStage.Canceled, t0)));
    }

    [Fact]
    public void RecordEvictedFromRing_FindReturnsNull_SnapshotNeverShowsRunningForMissingRecord()
    {
        for (var i = 0; i < 51; i++)
            _feed.Publish(Ev($"r{i}", TraceStage.Received, Now.AddSeconds(i)));

        Assert.Equal(50, _store.Snapshot().Count);
        Assert.Null(_store.Find("r0")); // evict oldest

        // D10: record evict → mapping trả null → UI hiển thị "không rõ", KHÔNG Running
        Assert.Null(LifecycleMapping.MonitorState(_store.Find("r0")));
        Assert.Equal(ApiCallState.Running, LifecycleMapping.MonitorState(Record("r1", ApiCallState.Running)));
    }
}
