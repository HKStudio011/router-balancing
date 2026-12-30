using Microsoft.EntityFrameworkCore;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Stats;
using RouterBalancing.Core.Storage;

namespace router_balancing_test.Stats;

/// <summary>
/// CONTRACT mục tiêu cho T008 (spec 005 — audit-truth-table.md D6/D7):
/// Stats có chiều model THẬT (<c>ByModel</c> nhóm theo <c>LogEntry.ResolvedModelKey</c>)
/// và account theo tên (<c>ByAccount</c> nhóm theo <c>LogEntry.AccountName</c>);
/// failover nhiều attempt → request count +1 (không nhân đôi, attempt là chiều riêng qua
/// trace event); dữ liệu cũ thiếu snapshot → nhóm "—" (không rõ, không suy diễn từ alias).
/// RED chủ đích: LogEntry.ResolvedModelKey/AccountName và StatsSnapshot.ByAccount chưa tồn tại.
/// </summary>
public class ObservabilityStatsDimensionsContractTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly IDbContextFactory<RouterBalancingDbContext> _factory;
    private readonly CapturingLog _log = new();
    private readonly TraceFeed _feed;
    private readonly RequestJournalWriter _writer;
    private readonly StatsService _stats;

    public ObservabilityStatsDimensionsContractTests()
    {
        DbInitializer.Initialize(_db.CreateFactory());
        _factory = _db.CreateFactory();
        _feed = new TraceFeed(_log);
        _writer = new RequestJournalWriter(_feed, _factory, _log, new StatsInvalidationSource(),
            new FixedTimeProvider(Now));
        _stats = new StatsService(_factory, new FixedTimeProvider(Now));
    }

    public void Dispose() => _db.Dispose();

    // Mốc cố định (mirror StatsServiceTests) — StatsService query với FixedTimeProvider cùng
    // mốc; seed event lùi 30s để nằm trong window [nửa đêm UTC, now] (lọc Timestamp <= now).
    // Trước đây seed theo Now thật +1s/+2s là timestamp tương lai → bị loại khỏi snapshot.
    // Writer sweep 30 phút cũng so với đồng hồ này — nếu writer chạy giờ thật, entry
    // 2026-10-11 bị coi là "quá cũ" và sweep trước khi terminal kịp ghi row.
    private static readonly DateTimeOffset Now = new(2026, 10, 11, 15, 30, 0, TimeSpan.Zero);

    private List<LogEntry> Rows()
    {
        using var db = _factory.CreateDbContext();
        return db.LogEntries.AsNoTracking().OrderBy(e => e.Id).ToList();
    }

    /// <summary>Mô phỏng 1 request qua combo: alias → attempt route (model lá + account) → terminal.</summary>
    private void WriteComboRequest(string id, string alias, string resolvedModel, string account)
    {
        var t0 = Now.AddSeconds(-30);
        _feed.Publish(new TraceEvent(id, TraceStage.Received, alias, null,
            null, null, null, null, t0));
        _feed.Publish(new TraceEvent(id, TraceStage.Attempt, alias,
            new TraceRoute(alias, "prov", account, ResolvedModel: resolvedModel),
            1, null, null, null, t0.AddSeconds(1)));
        _feed.Publish(new TraceEvent(id, TraceStage.Finished, alias, null,
            null, 200, true, null, t0.AddSeconds(2)));
    }

    [Fact]
    public async Task ByModel_GroupsResolvedModel_TwoRequestsSameAliasDifferentLeafModel()
    {
        WriteComboRequest("r1", "web-dev", "prov1/gpt-4o-mini", "Account A");
        WriteComboRequest("r2", "web-dev", "prov2/gpt-4o", "Account B");

        var snapshot = await _stats.GetRangeAsync(StatsRange.Today);

        // US4: thống kê tính model thật phía sau combo — 2 dòng riêng, không gộp theo alias
        Assert.Equal(2, snapshot.ByModel.Count);
        Assert.Contains(snapshot.ByModel, r => r.Key == "prov1/gpt-4o-mini" && r.Requests == 1);
        Assert.Contains(snapshot.ByModel, r => r.Key == "prov2/gpt-4o" && r.Requests == 1);
    }

    [Fact]
    public async Task ByAccount_GroupsAccountNameSnapshot()
    {
        WriteComboRequest("r1", "web-dev", "prov1/gpt-4o-mini", "Account A");
        WriteComboRequest("r2", "web-dev", "prov2/gpt-4o", "Account B");

        var snapshot = await _stats.GetRangeAsync(StatsRange.Today);

        Assert.Contains(snapshot.ByAccount, r => r.Key == "Account A" && r.Requests == 1);
        Assert.Contains(snapshot.ByAccount, r => r.Key == "Account B" && r.Requests == 1);
    }

    [Fact]
    public async Task Failover_TwoAttempts_RequestCountIsOne_AttemptIsSeparateDimension()
    {
        // 1 request failover: 2 attempt event, 1 dòng terminal
        var t0 = Now.AddSeconds(-30);
        _feed.Publish(new TraceEvent("r1", TraceStage.Received, "combo-x", null,
            null, null, null, null, t0));
        _feed.Publish(new TraceEvent("r1", TraceStage.Attempt, "combo-x",
            new TraceRoute("combo-x", "prov1", "Account A", ResolvedModel: "prov1/model-a"),
            1, 500, null, "http", t0.AddSeconds(1), AttemptDone: true));
        _feed.Publish(new TraceEvent("r1", TraceStage.Attempt, "combo-x",
            new TraceRoute("combo-x", "prov2", "Account B", ResolvedModel: "prov2/model-b"),
            2, null, null, null, t0.AddSeconds(2)));
        _feed.Publish(new TraceEvent("r1", TraceStage.Finished, "combo-x", null,
            null, 200, true, null, t0.AddSeconds(3)));

        Assert.Single(Rows()); // 1 request = 1 dòng terminal

        var snapshot = await _stats.GetRangeAsync(StatsRange.Today);
        Assert.Equal(1, snapshot.Requests); // không nhân đôi
        Assert.Equal(1, snapshot.ByModel.Single(r => r.Key == "prov2/model-b").Requests);
        Assert.Equal(1, snapshot.ByAccount.Single(r => r.Key == "Account B").Requests);

        // Attempt là chiều truy vết riêng — giữ trong trace feed, không vào request count
        Assert.Equal(2, _feed.Snapshot().Count(e => e.RequestId == "r1" && e.Stage == TraceStage.Attempt));
    }

    [Fact]
    public async Task LegacyRow_WithoutSnapshot_GroupsUnderUnknownPlaceholder_NoAliasGuess()
    {
        // Dữ liệu lịch sử trước release: chỉ có ModelKey (alias), không snapshot model thật/account
        using (var db = _factory.CreateDbContext())
        {
            db.LogEntries.Add(new LogEntry
            {
                Timestamp = Now.AddSeconds(-30),
                Severity = LogSeverity.Info,
                Category = LogCategory.Request,
                Message = "Request cũ",
                Outcome = RequestOutcome.Ok,
                ProviderKey = "old-prov",
                ModelKey = "old-alias",
                DurationMs = 100,
            });
            db.SaveChanges();
        }

        var snapshot = await _stats.GetRangeAsync(StatsRange.Today);

        // FR-010: không suy diễn — nhóm "không rõ" ("—" theo convention NULL key hiện có),
        // KHÔNG gán alias làm model thật
        Assert.Equal(1, snapshot.Requests);
        Assert.Contains(snapshot.ByModel, r => r.Key == "—" && r.Requests == 1);
        Assert.Contains(snapshot.ByAccount, r => r.Key == "—" && r.Requests == 1);
        Assert.DoesNotContain(snapshot.ByModel, r => r.Key == "old-alias");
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
