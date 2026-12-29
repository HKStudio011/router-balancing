using Microsoft.EntityFrameworkCore;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Stats;
using RouterBalancing.Core.Storage;

namespace router_balancing_test.Engine;

/// <summary>
/// CONTRACT mục tiêu cho T004/T005 (spec 005 — audit-truth-table.md D3):
/// Cancel phải phân biệt 4 nguồn qua metadata <c>RequestCancelSource</c>
/// (Client = client disconnect, UserApi = nút Huỷ/HTTP cancel endpoint,
/// System = shutdown/update withdraw generation, Upstream = lỗi upstream) —
/// mang trên TraceEvent.Canceled, ApiCallRecord và LogEntry.
/// KHÔNG tách ApiCallState (5 state giữ nguyên + Waiting; nguồn là thuộc tính event,
/// không phải state — enum serialize theo số giữa các generation).
/// Mapping outcome: Client/UserApi/System → journal Cancelled; Upstream → Error
/// (giữ nguyên semantics ErrorRate hiện có). RED chủ đích: contract chưa tồn tại.
/// Enum chỉ dùng ở vị trí body (named arg/assert) — tránh lỗi declaration-phase che
/// các lỗi contract còn lại trong lần build RED.
/// </summary>
public class ObservabilityCancelSourceContractTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly IDbContextFactory<RouterBalancingDbContext> _factory;
    private readonly CapturingLog _log = new();
    private readonly TraceFeed _feed;
    private readonly RequestJournalWriter _writer;

    public ObservabilityCancelSourceContractTests()
    {
        DbInitializer.Initialize(_db.CreateFactory());
        _factory = _db.CreateFactory();
        _feed = new TraceFeed(_log);
        _writer = new RequestJournalWriter(_feed, _factory, _log, new StatsInvalidationSource(),
            TimeProvider.System);
    }

    public void Dispose() => _db.Dispose();

    private static DateTimeOffset Now => DateTimeOffset.Now;

    private List<LogEntry> Rows()
    {
        using var db = _factory.CreateDbContext();
        return db.LogEntries.AsNoTracking().OrderBy(e => e.Id).ToList();
    }

    private void PublishReceived(string id)
    {
        _feed.Publish(new TraceEvent(id, TraceStage.Received, "m", null,
            null, null, null, null, Now));
    }

    [Fact]
    public void Canceled_FromClientDisconnect_JournalCancelledWithClientSource()
    {
        // Client ngắt khi đang chờ queue (ProxyApp RequestAborted) lẫn khi đang serve
        // (ServeAsync catch OCE → Aborted) đều là nguồn Client
        PublishReceived("r1");
        _feed.Publish(new TraceEvent("r1", TraceStage.Canceled, "m", null,
            null, null, null, null, Now.AddSeconds(1), CancelSource: RequestCancelSource.Client));

        var row = Assert.Single(Rows());
        Assert.Equal(RequestOutcome.Cancelled, row.Outcome);
        Assert.Equal(RequestCancelSource.Client, row.CancelSource);
    }

    [Fact]
    public void Canceled_FromUserOrApiCancel_JournalCancelledWithUserApiSource()
    {
        // Nút Huỷ UI và POST /v1/requests/{id}/cancel dùng chung RequestCancelService
        PublishReceived("r2");
        _feed.Publish(new TraceEvent("r2", TraceStage.Canceled, "m", null,
            null, null, null, null, Now.AddSeconds(1), CancelSource: RequestCancelSource.UserApi));

        var row = Assert.Single(Rows());
        Assert.Equal(RequestOutcome.Cancelled, row.Outcome);
        Assert.Equal(RequestCancelSource.UserApi, row.CancelSource);
    }

    [Fact]
    public void Canceled_FromSystemShutdown_JournalCancelledWithSystemSource()
    {
        // KeeperLifecycle.WithdrawPending rút pending khi handoff generation mới (update)
        PublishReceived("r3");
        _feed.Publish(new TraceEvent("r3", TraceStage.Canceled, "m", null,
            null, null, null, null, Now.AddSeconds(1), CancelSource: RequestCancelSource.System));

        var row = Assert.Single(Rows());
        Assert.Equal(RequestOutcome.Cancelled, row.Outcome);
        Assert.Equal(RequestCancelSource.System, row.CancelSource);
    }

    [Fact]
    public void Canceled_FromUpstreamFailure_JournalErrorWithUpstreamSource()
    {
        // Stream chết mid-stream khi client còn nối (FailureKind "network") là LỖI upstream:
        // journal giữ Error (ErrorRate không nuốt) + nguồn Upstream để phân biệt với cancel chủ đích
        PublishReceived("r4");
        _feed.Publish(new TraceEvent("r4", TraceStage.Canceled, "m", null,
            null, null, null, "network", Now.AddSeconds(1),
            CancelSource: RequestCancelSource.Upstream));

        var row = Assert.Single(Rows());
        Assert.Equal(RequestOutcome.Error, row.Outcome);
        Assert.Equal("network", row.ErrorCode);
        Assert.Equal(RequestCancelSource.Upstream, row.CancelSource);
    }

    [Fact]
    public void Canceled_WithoutSource_LegacyRowKeepsCancelledWithNullSource()
    {
        // Dữ liệu cũ / event không mang nguồn → Cancelled như cũ, source null = "không rõ"
        PublishReceived("r5");
        _feed.Publish(new TraceEvent("r5", TraceStage.Canceled, "m", null,
            null, null, null, null, Now.AddSeconds(1)));

        var row = Assert.Single(Rows());
        Assert.Equal(RequestOutcome.Cancelled, row.Outcome);
        Assert.Null(row.CancelSource);
    }

    [Fact]
    public void Canceled_WithSource_MonitorRecordCarriesSource()
    {
        // US3.2: API Monitor phân biệt được client ngắt với cancel từ UI/API — cùng 1 metadata
        var feed = new TraceFeed(_log);
        var store = new ApiMonitorStore(feed, new NullLog(), new ManualTimeProvider(DateTimeOffset.UtcNow));
        feed.Publish(new TraceEvent("r1", TraceStage.Received, "m", null,
            null, null, null, null, DateTimeOffset.UtcNow));
        feed.Publish(new TraceEvent("r1", TraceStage.Canceled, "m", null,
            null, null, null, null, DateTimeOffset.UtcNow.AddSeconds(1),
            CancelSource: RequestCancelSource.Client));

        var record = store.Find("r1");
        Assert.NotNull(record);
        Assert.Equal(ApiCallState.Cancelled, record!.State);
        Assert.Equal(RequestCancelSource.Client, record.CancelSource);
    }

    /// <summary>ILogService rỗng (mirror RequestJournalWriterTests.CapturingLog).</summary>
    private sealed class CapturingLog : ILogService
    {
        public event Action<LogEntry>? LogAdded { add { } remove { } }

        public void Write(LogEntry entry) { }
        public void Info(string message, LogCategory category = LogCategory.App) { }
        public void Warn(string message, LogCategory category = LogCategory.App) { }
        public void Error(string message, Exception? exception = null, LogCategory category = LogCategory.App) { }
        public void LogRequestUsage(string? requestId, long? clientKeyId, int promptTokens, int completionTokens) { }
        public IReadOnlyList<LogEntry> Query(LogQuery query) => [];
        public int Count(LogQuery query) => 0;
    }
}
