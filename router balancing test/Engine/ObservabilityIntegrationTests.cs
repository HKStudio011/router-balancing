using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Security;
using RouterBalancing.Core.Server;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Stats;
using RouterBalancing.Core.Storage;
using RouterBalancing.Keeper.Generations;
using RouterBalancing.Keeper.Requests;
using KeeperContracts = RouterBalancing.Contracts.Keeper.V1;

namespace router_balancing_test.Engine;

/// <summary>
/// Integration T009 (spec 005 Phase 5): đi hết pipeline THẬT — endpoint HTTP → queue →
/// dispatcher → combo resolver → handler — rồi assert journal (LogEntries), trace feed và
/// StatsService. Khác contract test (publish event tay), test tại đây KHÔNG tự publish gì:
/// mọi trace event sinh từ pipeline, kể cả 4 nguồn cancel (yêu cầu review T002 — wiring
/// phải được chứng minh qua đường thật, không chỉ qua event giả).
/// Host dùng Kestrel thật trên loopback (không TestServer) vì 2 đường cancel (Client
/// disconnect, Upstream chết giữa stream) phụ thuộc <c>HttpContext.RequestAborted</c> —
/// chỉ host HTTP thật mới relay abort của client vào token đó.
/// </summary>
public class ObservabilityIntegrationTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly IDbContextFactory<RouterBalancingDbContext> _factory;
    private readonly AppSettingsService _settings;
    private readonly LogService _log;
    private readonly DpapiSecretProtector _protector = new();
    private readonly ClientKeyService _clientKeys;
    private TraceFeed _feed = null!;
    private RequestJournalWriter _journal = null!;
    private StatsService _stats = null!;
    private WebApplication? _app;
    private HttpClient? _client;

    public ObservabilityIntegrationTests()
    {
        DbInitializer.Initialize(_db.CreateFactory());
        _factory = _db.CreateFactory();
        _settings = new AppSettingsService(_factory);
        // Transient retry 0: 401 phải xoay account NGAY (không retry cùng TK làm nhiễu đếm attempt)
        _settings.Set(SettingsKeys.TransientMaxRetries, 0);
        _settings.Set(SettingsKeys.DatasetExportEnabled, false);
        _log = new LogService(_factory);
        _clientKeys = new ClientKeyService(_factory);
    }

    public void Dispose()
    {
        _client?.Dispose();
        _app?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _log.Dispose();
        _settings.Dispose();
        _db.Dispose();
    }

    // ===== Scenario 1: combo 1 cấp — journal/stats mang model LÁ, không phải tên combo =====

    [Fact]
    public async Task OneLevelCombo_Request_JournalHasLeafModelAndStatsGroupByResolved()
    {
        var pid = SeedProvider("p1", ["leaf-a"]);
        SeedCombo("combo-a", ComboMode.Fallback, (1, ModelKey(pid, "leaf-a"), null));
        var client = await StartAsync(new ScriptedUpstream(_ => Sse()));

        var response = await client.PostAsync("/v1/chat/completions", ChatBody("combo-a"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var id = response.Headers.GetValues("X-Request-Id").Single();
        await WaitUntilTerminalRowAsync(id);

        var row = Assert.Single(TerminalRows(id));
        Assert.Equal("combo-a", row.ModelKey);          // alias client gửi giữ nguyên (CHOT plan §1)
        Assert.Equal("leaf-a", row.ResolvedModelKey);   // model LÁ thật, KHÔNG phải tên combo
        Assert.Equal("combo-a", row.ComboKey);
        Assert.Equal("a1", row.AccountName);
        Assert.Equal(RequestOutcome.Ok, row.Outcome);

        // Attempt trace cũng mang resolved model; combo 1 cấp: breadcrumb 1 hop = chính root
        // (behavior có sẵn của ComboPathOf — không phải phần scope T009)
        var attempt = Assert.Single(EventsOf(id), e => e.Stage == TraceStage.Attempt);
        Assert.Equal("leaf-a", attempt.Route!.ResolvedModel);
        Assert.Equal("combo-a", attempt.Route.Combo);
        Assert.Equal("combo-a", attempt.Route.ComboPath!.Single().Name);

        var snapshot = await _stats.GetRangeAsync(StatsRange.Today);
        var byModel = Assert.Single(snapshot.ByModel);
        Assert.Equal("leaf-a", byModel.Key);            // nhóm theo model lá, không gộp theo alias
        Assert.Equal(1, byModel.Requests);
        Assert.Equal("a1", Assert.Single(snapshot.ByAccount).Key);
    }

    // ===== Scenario 2: combo lồng — breadcrumb root→con qua aggregator thật =====

    [Fact]
    public async Task NestedCombo_Request_TraceBreadcrumbRootToInner_JournalCarriesLeaf()
    {
        var pid = SeedProvider("p1", ["leaf-b"]);
        var innerId = SeedCombo("inner", ComboMode.Fallback, (1, ModelKey(pid, "leaf-b"), null));
        SeedCombo("root", ComboMode.Fallback, (1, null, innerId));
        var client = await StartAsync(new ScriptedUpstream(_ => Sse()));

        var response = await client.PostAsync("/v1/chat/completions", ChatBody("root"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var id = response.Headers.GetValues("X-Request-Id").Single();
        await WaitUntilTerminalRowAsync(id);

        var attempt = Assert.Single(EventsOf(id), e => e.Stage == TraceStage.Attempt);
        Assert.NotNull(attempt.Route);
        Assert.Equal("leaf-b", attempt.Route!.ResolvedModel);
        Assert.Equal("root", attempt.Route.Combo);
        // Breadcrumb đúng thứ tự root → inner, không gồm lá (contract mockup B)
        Assert.Equal(2, attempt.Route.ComboPath!.Count);
        Assert.Equal("root", attempt.Route.ComboPath[0].Name);
        Assert.Equal("inner", attempt.Route.ComboPath[^1].Name);

        // Aggregator thật mà UI Live Trace dùng — giữ nguyên breadcrumb + resolved model
        var node = new TraceNodeAggregator(TimeSpan.FromSeconds(10)).Apply(attempt);
        Assert.Equal("root", node.Model);
        Assert.Equal("leaf-b", node.Route!.ResolvedModel);
        Assert.Equal("inner", node.Route.ComboPath![^1].Name);

        var row = Assert.Single(TerminalRows(id));
        Assert.Equal("root", row.ComboKey);             // combo snapshot = ROOT, không phải cấp con
        Assert.Equal("leaf-b", row.ResolvedModelKey);
        Assert.Equal(RequestOutcome.Ok, row.Outcome);
    }

    // ===== Scenario 3: failover đổi account — snapshot = attempt CUỐI, count = 1 =====

    [Fact]
    public async Task Failover_AccountUnauthorizedToSuccess_JournalIsLastAttempt_RequestCountOne()
    {
        SeedProvider("p1", ["m1"], ["a1", "a2"]);
        var client = await StartAsync(new ScriptedUpstream(key => key == "sk-p1-a1" ? Resp401() : Sse()));

        var response = await client.PostAsync("/v1/chat/completions", ChatBody("m1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var id = response.Headers.GetValues("X-Request-Id").Single();
        await WaitUntilTerminalRowAsync(id);

        var events = EventsOf(id);
        var fail = events.Single(e => e.Stage == TraceStage.Attempt && e.AttemptDone == true);
        Assert.Equal(401, fail.Status);
        Assert.Equal("a1", fail.Route!.Account);
        // 2 Attempt event trong trace ring: start a1 → done(401) → start a2
        var starts = events.Where(e => e.Stage == TraceStage.Attempt && e.AttemptDone == false).ToList();
        Assert.Equal(2, starts.Count);
        Assert.Equal("a1", starts[0].Route!.Account);
        Assert.Equal("a2", starts[1].Route!.Account);
        Assert.Equal(2, starts[1].Attempt);

        var row = Assert.Single(TerminalRows(id));      // 1 terminal/request — không nhân đôi
        Assert.Equal("a2", row.AccountName);            // snapshot = attempt CUỐI (TK mới)
        Assert.Equal("p1", row.ProviderKey);
        Assert.Equal("m1", row.ResolvedModelKey);
        Assert.Equal(RequestOutcome.Ok, row.Outcome);

        var snapshot = await _stats.GetRangeAsync(StatsRange.Today);
        Assert.Equal(1, snapshot.ByModel.Single(r => r.Key == "m1").Requests);
        Assert.Equal("a2", Assert.Single(snapshot.ByAccount).Key); // a1 fail không vào stats
    }

    // ===== Scenario 4: wiring 4 nguồn cancel qua đường thật =====

    [Fact]
    public async Task Cancel_ClientDisconnectDuringServe_JournalCancelledWithClientSource()
    {
        SeedProvider("p1", ["m1"]);
        var gate = new GatedUpstream();
        var client = await StartAsync(gate);

        using var cts = new CancellationTokenSource();
        var serving = client.PostAsync("/v1/chat/completions", ChatBody("m1"), cts.Token);
        var id = await WaitForAnyReceivedIdAsync();
        // Abort khi request đang SERVE (attempt đã chạy), không phải lúc còn trong queue
        await WaitUntilAsync(() => EventsOf(id).Any(e => e.Stage == TraceStage.Attempt),
            "attempt phải bắt đầu trước khi disconnect");
        cts.Cancel();
        // Client HTTP thật ngắt → Kestrel fires RequestAborted → dispatcher OCE → Aborted
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => serving);

        await WaitUntilTerminalRowAsync(id);
        var row = Assert.Single(TerminalRows(id));
        Assert.Equal(RequestOutcome.Cancelled, row.Outcome);
        Assert.Equal(RequestCancelSource.Client, row.CancelSource);
        Assert.Contains(EventsOf(id), e => e.Stage == TraceStage.Canceled
            && e.CancelSource == RequestCancelSource.Client);
        await WaitIdleAsync();
    }

    [Fact]
    public async Task Cancel_ControlApiCancel_JournalCancelledWithUserApiSource()
    {
        SeedProvider("p1", ["m1"]);
        var gate = new GatedUpstream();
        var client = await StartAsync(gate);
        var serving = client.PostAsync("/v1/chat/completions", ChatBody("m1"));
        await WaitUntilFirstAttemptAsync();
        // Drain đóng băng dispatcher — request 2 nằm yên trong queue, cancel không đua Take
        var drain = _app!.Services.GetRequiredService<DrainGate>();
        drain.BeginDrain();
        var queued = client.PostAsync("/v1/chat/completions", ChatBody("m1"));
        var queuedId = await WaitForQueuedIdAsync("m1");

        var cancel = await client.PostAsync($"/v1/requests/{queuedId}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);

        await WaitUntilTerminalRowAsync(queuedId);
        var row = Assert.Single(TerminalRows(queuedId));
        Assert.Equal(RequestOutcome.Cancelled, row.Outcome);
        // Nguồn điểm phát (RequestCancelService publish UserApi trước TrySetResult) thắng
        // H4-fallback (endpoint publish sau, không biết nguồn) qua FIFO của TraceFeed
        Assert.Equal(RequestCancelSource.UserApi, row.CancelSource);
        Assert.Equal(HttpStatusCode.BadRequest, (await queued).StatusCode);

        drain.CancelDrain();
        gate.Release();
        await WaitIdleAsync();
    }

    [Fact]
    public async Task Cancel_KeeperWithdrawPending_JournalCancelledWithSystemSource()
    {
        SeedProvider("p1", ["m1"]);
        var gate = new GatedUpstream();
        var client = await StartAsync(gate);
        var serving = client.PostAsync("/v1/chat/completions", ChatBody("m1"));
        await WaitUntilFirstAttemptAsync();
        var drain = _app!.Services.GetRequiredService<DrainGate>();
        drain.BeginDrain();
        var queued = client.PostAsync("/v1/chat/completions", ChatBody("m1"));
        var queuedId = await WaitForQueuedIdAsync("m1");

        // Withdraw generation thật (KeeperLifecycle) — nguồn System tại điểm rút pending
        var queue = _app!.Services.GetRequiredService<IRequestQueue>();
        var executions = _app!.Services.GetRequiredService<IExecutionList>();
        var lifecycle = new KeeperLifecycle(queue, executions);
        lifecycle.StartStandby();
        await lifecycle.OpenIngress(Command("gen-int"));
        var pending = new KeeperPendingRequestRegistry();
        pending.Register(Envelope(queuedId, "gen-int"));

        await lifecycle.WithdrawPending(Command("gen-int"), pending, default, _feed);

        await WaitUntilTerminalRowAsync(queuedId);
        var row = Assert.Single(TerminalRows(queuedId));
        Assert.Equal(RequestOutcome.Cancelled, row.Outcome);
        Assert.Equal(RequestCancelSource.System, row.CancelSource);
        Assert.Equal(HttpStatusCode.BadRequest, (await queued).StatusCode);

        drain.CancelDrain();
        gate.Release();
        await WaitIdleAsync();
    }

    [Fact]
    public async Task Cancel_UpstreamStreamDiesMidStream_JournalErrorWithUpstreamSource()
    {
        SeedProvider("p1", ["m1"]);
        var client = await StartAsync(new ScriptedUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new BrokenSseContent(),
        }));

        // HeadersRead: head 200 về khi stream còn sống — giữ connection tới khi terminal publish
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = ChatBody("m1", stream: true),
        };
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var id = response.Headers.GetValues("X-Request-Id").Single();

        await WaitUntilAsync(() => EventsOf(id).Any(e => e.Stage is TraceStage.Canceled or TraceStage.Finished),
            "terminal phải publish khi client còn nối (không thì nguồn bị suy thành Client)");
        await WaitUntilTerminalRowAsync(id);
        var row = Assert.Single(TerminalRows(id));
        // Lỗi upstream → journal giữ Error (ErrorRate không nuốt) + nguồn Upstream
        Assert.Equal(RequestOutcome.Error, row.Outcome);
        Assert.Equal(RequestCancelSource.Upstream, row.CancelSource);
        Assert.Equal("network", row.ErrorCode);
    }

    // ===== Scenario 5 (data cũ thiếu snapshot → "—"): đã phủ đủ ở unit test
    // ObservabilityStatsDimensionsContractTests.LegacyRow_WithoutSnapshot_* và
    // ObservabilityResolvedModelContractTests.LegacyRow_WithoutAttempt_* — integration chỉ
    // lặp lại query trên row cũ không thêm giá trị, bỏ theo scope T009. =====

    // ===== Fixture =====

    /// <summary>
    /// Dựng host proxy THẬT (Kestrel loopback port 0): endpoint + dispatcher + resolver + combo
    /// đều thật. Journal writer/Stats dựng NGOÀI DI nhưng subscribe đúng feed instance được
    /// pre-register TRƯỚC <see cref="ProxyApp.ConfigureServices"/> (fallback only-if-absent
    /// nhường chỗ) — mirror TraceIntegrationTests; DI của proxy không đăng ký writer.
    /// </summary>
    private async Task<HttpClient> StartAsync(IUpstreamClient upstream)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton<IAppSettingsService>(_settings);
        builder.Services.AddSingleton<ILogService>(_log);
        builder.Services.AddSingleton<IClientKeyService>(_clientKeys);
        builder.Services.AddSingleton(_factory);

        _feed = new TraceFeed(_log);
        builder.Services.AddSingleton<ITraceFeed>(_feed);
        _stats = new StatsService(_factory, TimeProvider.System);
        // Journal writer NGOÀI DI nhưng subscribe feed THẬT — không có nó thì không dòng
        // LogEntries nào được ghi (proxy DI không đăng ký writer)
        _journal = new RequestJournalWriter(_feed, _factory, _log, new StatsInvalidationSource(),
            TimeProvider.System);

        ProxyApp.ConfigureServices(builder, _protector, new DirectProxyPool());
        // Đăng ký SAU ConfigureServices → wins (last registration), stub thay OpenAiUpstreamClient
        builder.Services.AddSingleton(upstream);

        var app = builder.Build();
        ProxyApp.ConfigurePipeline(app);
        await app.StartAsync();
        _app = app;
        _client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        return _client;
    }

    private long SeedProvider(string name, string[] modelIds, string[]? accountNames = null)
    {
        using var db = _db.CreateFactory().CreateDbContext();
        var provider = new Provider
        {
            Name = name,
            BaseUrl = "https://api.openai.com",
            // ComboResolver Finalize lọc OpenAI — thiếu Type là resolve trả rỗng
            Type = ProviderType.OpenAI,
            MaxConcurrent = 4,
        };
        foreach (var modelId in modelIds)
            provider.Models.Add(new Model { ModelId = modelId, Enabled = true });
        foreach (var accountName in accountNames ?? ["a1"])
        {
            provider.Accounts.Add(new ProviderAccount
            {
                Name = accountName,
                Enabled = true,
                ApiKeyEncrypted = _protector.Protect($"sk-{name}-{accountName}"),
            });
        }
        db.Providers.Add(provider);
        db.SaveChanges();
        return provider.Id;
    }

    /// <summary>Seed combo DB thật — TargetModelId là PK của Model (không phải chuỗi ModelId).</summary>
    private long SeedCombo(string name, ComboMode mode,
        params (int Position, long? TargetModelId, long? TargetComboId)[] items)
    {
        using var db = _db.CreateFactory().CreateDbContext();
        var combo = new Combo { Name = name, Mode = mode };
        foreach (var (position, targetModel, targetCombo) in items)
        {
            combo.Items.Add(new ComboItem
            {
                Position = position,
                TargetModelId = targetModel,
                TargetComboId = targetCombo,
            });
        }
        db.Combos.Add(combo);
        db.SaveChanges();
        return combo.Id;
    }

    private long ModelKey(long providerId, string modelId)
    {
        using var db = _db.CreateFactory().CreateDbContext();
        return db.Models.AsNoTracking().First(m => m.ProviderId == providerId && m.ModelId == modelId).Id;
    }

    private static StringContent ChatBody(string model, bool stream = false) =>
        new($"{{\"model\":\"{model}\",\"messages\":[{{\"role\":\"user\"}}],\"stream\":{(stream ? "true" : "false")}}}",
            Encoding.UTF8, "application/json");

    private static HttpResponseMessage Sse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("data: {\"x\":1}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream"),
    };

    private static HttpResponseMessage Resp401() => new(HttpStatusCode.Unauthorized)
    {
        Content = new StringContent("""{"error":{"message":"bad key"}}""", Encoding.UTF8, "application/json"),
    };

    /// <summary>Upstream theo script — factory nhận apiKey để test phân biệt TK (failover).</summary>
    private sealed class ScriptedUpstream(Func<string, HttpResponseMessage> factory) : IUpstreamClient
    {
        public Task<HttpResponseMessage> PostAsync(
            Provider provider, string apiKey, string path, byte[] body, string idempotencyKey,
            CancellationToken ct) =>
            Task.FromResult(factory(apiKey));
    }

    /// <summary>
    /// Upstream giữ request tới khi Release — request 1 chiếm slot cho request 2 đứng queue.
    /// Quan sát ct (RequestAborted): client disconnect giữa serve truyền OCE thật vào dispatcher
    /// (đường đúng của nguồn Client), không phải signal test tự đốt.
    /// </summary>
    private sealed class GatedUpstream : IUpstreamClient
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        public async Task<HttpResponseMessage> PostAsync(
            Provider provider, string apiKey, string path, byte[] body, string idempotencyKey,
            CancellationToken ct)
        {
            await _release.Task.WaitAsync(ct);
            return Sse();
        }
    }

    /// <summary>
    /// Copy BrokenSseContent từ ProxyRequestHandlerTests: chunk đầu forward được cho client
    /// (pipe có byte → không rơi nhánh đỏ #7), lần đọc kế nổ IOException — dispatcher map
    /// HasStarted → Aborted → endpoint suy nguồn Upstream + failureKind "network".
    /// </summary>
    private sealed class BrokenSseContent : HttpContent
    {
        public BrokenSseContent() =>
            Headers.TryAddWithoutValidation("Content-Type", "text/event-stream");

        // Đọc qua CreateContentReadStreamAsync — trả thẳng stream hỏng, không buffer qua
        // SerializeToStreamAsync (tránh nuốt lỗi vào LoadIntoBuffer)
        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new BrokenSseStream());

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        private sealed class BrokenSseStream : Stream
        {
            private const string FirstChunk = "data: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\n";
            private bool _delivered;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count) =>
                Deliver(buffer.AsSpan(offset, count));

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
                ValueTask.FromResult(Deliver(buffer.Span));

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
                CancellationToken ct) =>
                Task.FromResult(Deliver(buffer.AsSpan(offset, count)));

            private int Deliver(Span<byte> buffer)
            {
                if (_delivered)
                    throw new IOException("upstream stream broke mid-chunk");
                _delivered = true;
                var bytes = Encoding.UTF8.GetBytes(FirstChunk);
                bytes.CopyTo(buffer);
                return bytes.Length;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) =>
                throw new NotSupportedException();
        }
    }

    // ===== Event/row helpers =====

    private IReadOnlyList<TraceEvent> EventsOf(string requestId) =>
        _feed.Snapshot().Where(e => e.RequestId == requestId).ToList();

    private List<LogEntry> Rows()
    {
        using var db = _factory.CreateDbContext();
        return db.LogEntries.AsNoTracking().OrderBy(e => e.Id).ToList();
    }

    /// <summary>
    /// Chỉ dòng terminal journal của 1 request — loại row log_attempt/usage không Outcome
    /// (dispatcher ghi Warn attempt-fail không có Outcome và một số row có RequestId).
    /// </summary>
    private IReadOnlyList<LogEntry> TerminalRows(string requestId) =>
        Rows().Where(r => r.RequestId == requestId && r.Outcome is not null).ToList();

    private Task WaitUntilTerminalRowAsync(string requestId) =>
        WaitUntilAsync(() => TerminalRows(requestId).Count > 0,
            $"journal row terminal của {requestId} phải được ghi");

    private async Task WaitUntilFirstAttemptAsync()
    {
        await WaitUntilAsync(() => _feed.Snapshot().Any(e => e.Stage == TraceStage.Attempt),
            "request đầu phải vào attempt");
    }

    /// <summary>
    /// Lấy RequestId từ feed (Received event) — dùng khi response không bao giờ về (client
    /// sẽ bị ngắt) nên không đọc được header X-Request-Id.
    /// </summary>
    private async Task<string> WaitForAnyReceivedIdAsync()
    {
        await WaitUntilAsync(() => _feed.Snapshot().Any(e => e.Stage == TraceStage.Received),
            "request phải vào pipeline");
        return _feed.Snapshot().First(e => e.Stage == TraceStage.Received).RequestId;
    }

    private async Task<string> WaitForQueuedIdAsync(string model)
    {
        var queue = _app!.Services.GetRequiredService<IRequestQueue>();
        for (var i = 0; i < 200; i++)
        {
            var hit = queue.Snapshot().FirstOrDefault(r => r.Model == model);
            if (hit is not null)
                return hit.Id;
            await Task.Delay(25);
        }
        throw new TimeoutException($"Request '{model}' không vào queue trong 5s.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition(), because);
    }

    /// <summary>Chờ mọi request rời execution slot — host dispose không treo trên in-flight.</summary>
    private async Task WaitIdleAsync()
    {
        var executions = _app!.Services.GetRequiredService<IExecutionList>();
        await WaitUntilAsync(() => executions.TotalInFlight == 0,
            "request đang serve phải rời slot trước khi dispose host");
    }

    private static KeeperContracts.HandoffCommand Command(string generation) => new()
    {
        HandoffId = "handoff-int",
        HandoffEpoch = 7,
        GenerationId = generation,
        CommandRevision = 1,
    };

    private static KeeperContracts.RequestEnvelope Envelope(string requestId, string generation) => new()
    {
        ProtocolMajor = 1,
        RequestId = requestId,
        GenerationId = generation,
        InternalAttempt = 1,
        Endpoint = KeeperContracts.ProxyEndpoint.Chat,
        Priority = KeeperContracts.RequestPriority.Normal,
        AdmissionOrder = 1,
    };
}
