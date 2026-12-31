using Microsoft.EntityFrameworkCore;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Stats;
using RouterBalancing.Core.Storage;

namespace router_balancing_test.Engine;

/// <summary>
/// CONTRACT mục tiêu cho T003/T004 (spec 005 — audit-truth-table.md D2/D4/D5):
/// ModelKey giữ nguyên = alias client gửi (CHOT plan §1); model thật ở lá cuối đi qua
/// <c>TraceRoute.ResolvedModel</c> trên Attempt event rồi được journal snapshot thành
/// <c>LogEntry.ResolvedModelKey</c>. Kèm <c>ComboKey</c> + <c>AccountName</c> (theo TÊN).
/// Các test tham chiếu contract CHƯA tồn tại → không compile = RED chủ đích cho T003/T004.
/// </summary>
public class ObservabilityResolvedModelContractTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly IDbContextFactory<RouterBalancingDbContext> _factory;
    private readonly CapturingLog _log = new();
    private readonly TraceFeed _feed;
    private readonly RequestJournalWriter _writer;

    public ObservabilityResolvedModelContractTests()
    {
        DbInitializer.Initialize(_db.CreateFactory());
        _factory = _db.CreateFactory();
        _feed = new TraceFeed(_log);
        _writer = new RequestJournalWriter(_feed, _factory, _log, new StatsInvalidationSource(),
            TimeProvider.System);
    }

    public void Dispose() => _db.Dispose();

    private static DateTimeOffset Now => DateTimeOffset.Now;

    private static TraceEvent Ev(string id, TraceStage stage, string model, DateTimeOffset at,
        TraceRoute? route = null, int? status = null, bool? success = null) =>
        new(id, stage, model, route, null, status, success, null, at);

    private List<LogEntry> Rows()
    {
        using var db = _factory.CreateDbContext();
        return db.LogEntries.AsNoTracking().OrderBy(e => e.Id).ToList();
    }

    [Fact]
    public void Attempt_ThroughOneLevelCombo_CarriesResolvedModelOnRoute()
    {
        var route = new TraceRoute("web-dev", "OpenRouter", "Account A",
            ResolvedModel: "openrouter/gpt-4o-mini");
        Assert.Equal("openrouter/gpt-4o-mini", route.ResolvedModel);
        Assert.Null(route.ComboPath); // combo 1 cấp: không breadcrumb (giữ hành vi cũ)
    }

    [Fact]
    public void Attempt_ThroughNestedCombo_CarriesBreadcrumbOfEachLevel()
    {
        var route = new TraceRoute("root-combo", "prov2", "Account B",
            ResolvedModel: "prov2/claude-haiku",
            ComboPath:
            [
                new TraceHop("root-combo", ComboMode.Fallback),
                new TraceHop("inner", ComboMode.RoundRobin),
            ]);

        Assert.Equal("prov2/claude-haiku", route.ResolvedModel);
        Assert.Equal(2, route.ComboPath!.Count); // đường đi lồng: root → inner (không gồm lá)
        Assert.Equal("inner", route.ComboPath[^1].Name);
    }

    [Fact]
    public void Finished_AfterComboAttempt_JournalHasResolvedModel_KeepsAliasInModelKey()
    {
        var t0 = Now;
        _feed.Publish(Ev("r1", TraceStage.Received, "my-combo", t0));
        _feed.Publish(Ev("r1", TraceStage.Attempt, "my-combo", t0.AddSeconds(1),
            route: new TraceRoute("my-combo", "prov1", "Account A",
                ResolvedModel: "prov1/gpt-4o-mini")));
        _feed.Publish(Ev("r1", TraceStage.Finished, "my-combo", t0.AddSeconds(2),
            status: 200, success: true));

        var row = Assert.Single(Rows());
        // CHOT: ModelKey = alias yêu cầu ban đầu; ResolvedModelKey = model thật lá cuối
        Assert.Equal("my-combo", row.ModelKey);
        Assert.Equal("prov1/gpt-4o-mini", row.ResolvedModelKey);
        Assert.Equal("my-combo", row.ComboKey);
        Assert.Equal("Account A", row.AccountName);
        Assert.Equal("prov1", row.ProviderKey);
    }

    [Fact]
    public void Finished_AfterNestedCombo_JournalHasLeafModelAndRootCombo()
    {
        var t0 = Now;
        _feed.Publish(Ev("r1", TraceStage.Received, "root-combo", t0));
        _feed.Publish(Ev("r1", TraceStage.Attempt, "root-combo", t0.AddSeconds(1),
            route: new TraceRoute("root-combo", "prov2", "Account B",
                ResolvedModel: "prov2/claude-haiku",
                ComboPath:
                [
                    new TraceHop("root-combo", ComboMode.Fallback),
                    new TraceHop("inner", ComboMode.RoundRobin),
                ])));
        _feed.Publish(Ev("r1", TraceStage.Finished, "root-combo", t0.AddSeconds(2),
            status: 200, success: true));

        var row = Assert.Single(Rows());
        Assert.Equal("prov2/claude-haiku", row.ResolvedModelKey);
        Assert.Equal("root-combo", row.ComboKey);
        Assert.Equal("Account B", row.AccountName);
    }

    [Fact]
    public void Failover_TwoAttempts_JournalResolvedModelIsLastAttempt()
    {
        var t0 = Now;
        _feed.Publish(Ev("r1", TraceStage.Received, "combo-x", t0));
        _feed.Publish(Ev("r1", TraceStage.Attempt, "combo-x", t0.AddSeconds(1),
            route: new TraceRoute("combo-x", "prov1", "Account A",
                ResolvedModel: "prov1/model-a")));
        _feed.Publish(new TraceEvent("r1", TraceStage.Attempt, "combo-x",
            new TraceRoute("combo-x", "prov1", "Account A", ResolvedModel: "prov1/model-a"),
            1, 500, null, "http", t0.AddSeconds(1.5), AttemptDone: true));
        _feed.Publish(Ev("r1", TraceStage.Attempt, "combo-x", t0.AddSeconds(2),
            route: new TraceRoute("combo-x", "prov2", "Account B",
                ResolvedModel: "prov2/model-b")));
        _feed.Publish(Ev("r1", TraceStage.Finished, "combo-x", t0.AddSeconds(3),
            status: 200, success: true));

        var row = Assert.Single(Rows());
        Assert.Equal("prov2/model-b", row.ResolvedModelKey); // attempt cuối thắng
        Assert.Equal("prov2", row.ProviderKey);
        Assert.Equal("Account B", row.AccountName);
    }

    [Fact]
    public void LegacyRow_WithoutAttempt_SnapshotStaysUnknown_NotAliasGuess()
    {
        // Request hủy trước khi chọn route / dữ liệu cũ: không có Attempt → không suy diễn
        var t0 = Now;
        _feed.Publish(Ev("r1", TraceStage.Received, "old-alias", t0));
        _feed.Publish(Ev("r1", TraceStage.Canceled, "old-alias", t0.AddSeconds(1)));

        var row = Assert.Single(Rows());
        Assert.Equal("old-alias", row.ModelKey);
        Assert.Null(row.ResolvedModelKey); // "không rõ" — FR-010, không gán alias làm model thật
        Assert.Null(row.AccountName);
        Assert.Null(row.ComboKey);
    }

    [Fact]
    public void TraceNodeAggregator_KeepsResolvedModelOnRoute_ForLiveTrace()
    {
        // US1: Live Trace hiện model phía sau combo — node giữ Route.ResolvedModel để UI render
        var agg = new TraceNodeAggregator(TimeSpan.FromSeconds(10));
        var node = agg.Apply(new TraceEvent("r1", TraceStage.Attempt, "my-combo",
            new TraceRoute("my-combo", "prov1", "Account A",
                ResolvedModel: "prov1/gpt-4o-mini"),
            1, null, null, null, DateTimeOffset.Now));

        Assert.Equal("my-combo", node.Model); // model yêu cầu ban đầu
        Assert.Equal("prov1/gpt-4o-mini", node.Route!.ResolvedModel); // model thật
    }

    /// <summary>ILogService ghi vào list (mirror RequestJournalWriterTests.CapturingLog).</summary>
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
