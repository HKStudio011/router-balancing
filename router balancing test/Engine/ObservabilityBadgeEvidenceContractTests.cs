using RouterBalancing.Core.Engine;

namespace router_balancing_test.Engine;

/// <summary>
/// CONTRACT khóa cho T007 (spec 005 — audit-truth-table.md D8/D9): badge "headers sent"
/// và badge priority chỉ render khi có event nguồn tương ứng (FR-004/FR-005/SC-003).
/// Badge render ở RequestTrace.razor: <c>node.HeadersSent == true</c> và
/// <c>TraceNodeAggregator.PriorityTag(node.Priority)</c> — test khóa rule ở aggregator,
/// nơi mapping trung tâm T006 sẽ giữ nguyên ngữ nghĩa.
/// Các test này compile với code hiện tại (event nguồn đã tồn tại) — pass = contract giữ,
/// fail = ai đó đã phá evidence-rule.
/// </summary>
public class ObservabilityBadgeEvidenceContractTests
{
    private readonly TraceNodeAggregator _agg = new(TimeSpan.FromSeconds(10));

    private static TraceEvent Ev(string id, TraceStage stage, DateTimeOffset at,
        RequestPriority? priority = null, bool? headersSent = null) =>
        new(id, stage, "m", null, null, null, null, null, at,
            Priority: priority, HeadersSent: headersSent);

    [Fact]
    public void HeadersBadge_AppearsOnlyAfterG2EventCarriesIt()
    {
        var t0 = DateTimeOffset.Now;
        var node = _agg.Apply(Ev("r1", TraceStage.Received, t0));
        Assert.Null(node.HeadersSent); // chưa có evidence → UI không render badge

        node = _agg.Apply(Ev("r1", TraceStage.Received, t0.AddSeconds(1), headersSent: true));
        Assert.True(node.HeadersSent); // G2: head 200 đã commit (stream only)
    }

    [Fact]
    public void NonStreamRequest_NeverCarriesHeadersEvidence()
    {
        // Non-stream không có flush point → không bao giờ có G2 → không badge
        var t0 = DateTimeOffset.Now;
        _agg.Apply(Ev("r1", TraceStage.Received, t0));
        _agg.Apply(Ev("r1", TraceStage.DispatchStarted, t0.AddSeconds(1)));
        var node = _agg.Apply(new TraceEvent("r1", TraceStage.Finished, "m", null,
            null, 200, true, null, t0.AddSeconds(2)));

        Assert.Null(node.HeadersSent);
    }

    [Fact]
    public void PriorityBadge_NormalHidden_HighAndHighestShown()
    {
        Assert.Null(TraceNodeAggregator.PriorityTag(null));
        Assert.Null(TraceNodeAggregator.PriorityTag(RequestPriority.Normal));
        Assert.Equal("trace-tag--prio-high",
            TraceNodeAggregator.PriorityTag(RequestPriority.High));
        Assert.Equal("trace-tag--prio-highest",
            TraceNodeAggregator.PriorityTag(RequestPriority.Highest));
    }

    [Fact]
    public void PriorityBadge_ReflectsPriorityCarriedByEvent()
    {
        // Request có priority Normal thật (không header X-Priority) → không badge
        var t0 = DateTimeOffset.Now;
        var node = _agg.Apply(Ev("r1", TraceStage.Received, t0, priority: RequestPriority.Normal));
        Assert.Equal(RequestPriority.Normal, node.Priority);
        Assert.Null(TraceNodeAggregator.PriorityTag(node.Priority));

        // Request có priority Highest thật (X-Priority: max) → badge amber
        node = _agg.Apply(Ev("r2", TraceStage.Received, t0, priority: RequestPriority.Highest));
        Assert.Equal(RequestPriority.Highest, node.Priority);
        Assert.NotNull(TraceNodeAggregator.PriorityTag(node.Priority));
    }

    [Fact]
    public void PriorityUpdate_MidStream_MergesWithoutMovingAnchorFromAttempt()
    {
        // Edge case spec: priority update giữa lúc trace render — merge rule field-level,
        // event Received trên node đã tồn tại KHÔNG kéo Stage về queue (spec §2.5)
        var t0 = DateTimeOffset.Now;
        _agg.Apply(Ev("r1", TraceStage.Received, t0, priority: RequestPriority.Normal));
        _agg.Apply(Ev("r1", TraceStage.DispatchStarted, t0.AddSeconds(1)));
        _agg.Apply(Ev("r1", TraceStage.Attempt, t0.AddSeconds(2)));

        var node = _agg.Apply(Ev("r1", TraceStage.Received, t0.AddSeconds(3),
            priority: RequestPriority.Highest));

        Assert.Equal(RequestPriority.Highest, node.Priority); // badge cập nhật
        Assert.Equal(TraceStage.Attempt, node.Stage);          // dot không chạy ngược
        Assert.Equal(TraceAnchor.Attempt, TraceNodeAggregator.AnchorOf(node));
    }
}
