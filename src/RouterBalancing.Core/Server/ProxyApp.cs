using System.IO.Pipelines;
using System.Net.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RouterBalancing.Core.Capabilities;
using RouterBalancing.Core.Combos;
using RouterBalancing.Core.Dataset;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Providers;
using RouterBalancing.Core.Proxies;
using RouterBalancing.Core.Security;
using RouterBalancing.Core.Storage;
using RouterBalancing.Core.Update;
using RouterBalancing.Core.Usage;

namespace RouterBalancing.Core.Server;

/// <summary>Thông tin accepted được phát sau khi request đã validate và enqueue thành công.</summary>
public sealed record ProxyRequestAccepted(bool IsStream, string Model, long? ClientKeyId);

/// <summary>
/// Cấu hình WebApplication cho proxy — tách khỏi ProxyHost để integration test
/// dựng cùng pipeline qua TestServer (spec 3A §2.1), tránh 2 nơi diverge.
/// Tách 2 method vì middleware/map phải chạy sau Build(): DI đóng băng sau Build.
/// </summary>
public static class ProxyApp
{
    /// <summary>
    /// Đăng ký DI cho proxy. Phải gọi TRƯỚC <c>builder.Build()</c>.
    /// </summary>
    /// <param name="builder">Builder do ProxyHost (hoặc test) tạo.</param>
    /// <param name="protector">Giải mã API key provider — đăng ký singleton dùng chung.</param>
    /// <param name="pool">Pool proxy dùng chung — app truyền ProxyPool singleton, test truyền double.</param>
    public static void ConfigureServices(WebApplicationBuilder builder, ISecretProtector protector, IProxyPool pool)
    {
        builder.Services.AddSingleton(protector);

        // Test container chỉ gọi ConfigureServices → pool instance (DirectProxyPool) vào;
        // app container có thể đã đăng ký ProxyPool trước → không ghi đè
        if (!builder.Services.Any(d => d.ServiceType == typeof(IProxyPool)))
        {
            builder.Services.AddSingleton(pool);
        }

        if (!builder.Services.Any(d => d.ServiceType == typeof(ITraceFeed)))
            builder.Services.AddSingleton<ITraceFeed, TraceFeed>(); // fallback cho test harness; app đã đăng ký instance ở StartAsync

        if (!builder.Services.Any(d => d.ServiceType == typeof(IApiMonitorStore)))
            builder.Services.AddSingleton<IApiMonitorStore, ApiMonitorStore>(); // fallback test harness; app đã đăng ký instance ở StartAsync

        // ProxyRequestHandler resolve IDatasetSink từ container này — thiếu dòng thì request đầu
        // nổ DI. Fallback cho test harness dựng container qua ConfigureServices mà không qua
        // ProxyHost.StartAsync; app (MAUI) đăng ký singleton + StartAsync forward instance
        // thật TRƯỚC khi gọi method này → only-if-absent nhường chỗ
        if (!builder.Services.Any(d => d.ServiceType == typeof(IDatasetSink)))
            builder.Services.AddSingleton<IDatasetSink, DatasetSink>();

        // Fallback cho test harness dựng container qua ConfigureServices mà không qua
        // ProxyHost.StartAsync; app (MAUI) đăng ký singleton + StartAsync forward instance
        // thật TRƯỚC khi gọi method này → only-if-absent nhường chỗ
        if (!builder.Services.Any(d => d.ServiceType == typeof(DrainGate)))
            builder.Services.AddSingleton<DrainGate>();

        builder.Services.AddTransient<ProxyHealthHandler>();
        // Resolver singleton: dispatch theo provider+account (most-specific-wins, D1)
        builder.Services.AddSingleton<IProxySelectionResolver, ProxySelectionResolver>();

        // Cancel: nguồn sự thật DUY NHẤT cho HTTP endpoint và nút Huỷ trong UI (spec §5.1)
        builder.Services.AddSingleton<IRequestCancelService, RequestCancelService>();

        // Đổi ưu tiên: nguồn sự thật cho nút đổi priority trong RequestDetailModal —
        // cùng IRequestQueue.SetPriority với luật 1-Highest và publish trace G3
        builder.Services.AddSingleton<IRequestPriorityService, RequestPriorityService>();

        // Chính sách timeout đường forward chat (2026-10-04): app KHÔNG tự cắt request —
        // client→app và app→provider không có timeout; client→provider do client quyết
        // định qua disconnect (RequestAborted). Timeout 100s (default) cắt SSE giữa chừng,
        // ConnectTimeout finite cắt kết nối đang mở tới provider — cả hai đặt vô hạn.
        // Proxy + health handler: outbound request qua pool (spec proxy-pool §4),
        // hết proxy sống thì handler tự attempt direct cuối.
        builder.Services.AddHttpClient(OpenAiUpstreamClient.HttpClientName,
            client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(CreateUpstreamHandler)
            .AddHttpMessageHandler<ProxyHealthHandler>()
            // SAU ProxyHealthHandler: pick proxy xong (ProxyContext set) mới reroute
            // sang sidecar — sidecarHandler đọc context gắn X-Proxy-Url, rồi clear
            // context để connect loopback không đi qua outbound proxy.
            .AddHttpMessageHandler<OpenCodeSidecarHandler>();

        // Sidecar Go cho OpenCode free tier — gate chặn TLS Schannel (.NET) bằng
        // JA3/JA4; sidecar forward với crypto/tls. Singleton giữ nguyên process
        // qua các request; Dispose khi container dừng (kill process).
        builder.Services.AddSingleton<IOpenCodeSidecarService>(sp => new OpenCodeSidecarService(
            ResolveSidecarBinaryPath(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<OpenCodeSidecarService>>()));
        builder.Services.AddTransient<OpenCodeSidecarHandler>();

        // AddHttpMessageHandler<THandler> chỉ resolve THandler từ DI, không tự đăng ký
        // ("must be registered as a transient service") — thiếu dòng này thì lần gửi
        // đầu qua client provider-probe ném InvalidOperationException lúc build pipeline
        builder.Services.AddTransient<ProviderProbeTimeoutHandler>();
        // provider-probe (spec manual-retry §3.5, V6): client probe provider
        // trong container proxy — connect 60s (G6), per-request timeout qua
        // ProviderProbeTimeoutHandler (đổi setting có hiệu lực ngay), proxy pool y hệt MauiProgram
        builder.Services.AddHttpClient(ProviderRequestFactory.HttpClientName,
            client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                Proxy = new RoundRobinWebProxy(),
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(60),
            })
            .AddHttpMessageHandler<ProxyHealthHandler>()
            .AddHttpMessageHandler<ProviderProbeTimeoutHandler>();

        // Queue-first 3B (spec §2.1): endpoint chỉ enqueue + chờ outcome;
        // DispatcherLoop (hosted service) resolve → chọn → serve.
        builder.Services.AddSingleton<IRequestQueue, RequestQueue>();
        // Restore queue-snapshot trước khi DispatcherLoop start — cùng container để
        // resolve IRequestQueue/monitor/trace thật (spec §8)
        builder.Services.AddSingleton<QueueSnapshotRestorer>();
        builder.Services.AddSingleton<IExecutionList, ExecutionList>();
        builder.Services.AddSingleton<IComboResolver, ComboResolver>();
        builder.Services.AddSingleton<IComboCapabilityCalculator, ComboCapabilityCalculator>();
        // Capability reader (spec capability-model §7): /v1/models và combo calculator đọc
        // fact capability qua đúng một accessor. App (MauiProgram) đã đăng ký trước —
        // trùng đăng ký vô hại (reader stateless, cùng implementation); test container chỉ
        // đi qua method này nên bắt buộc phải có ở đây.
        builder.Services.AddSingleton<IModelCapabilityReader, ModelCapabilityReader>();
        builder.Services.AddSingleton<IModelSelector, ModelSelector>();
        builder.Services.AddSingleton<IUpstreamClient, OpenAiUpstreamClient>();
        builder.Services.AddSingleton<ProxyRequestHandler>();
        // Đồng hồ system — service time-sensitive trong proxy container
        // (ClientKeyRateLimiter) resolve cùng 1 instance
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IUsageDailyService, UsageDailyService>();
        builder.Services.AddSingleton<IClientKeyRateLimiter, ClientKeyRateLimiter>();
        // Fallback cho test harness; app (MAUI) đã đăng ký singleton và ProxyHost.StartAsync
        // re-register ĐÚNG instance đó trước → only-if-absent nhường chỗ, UI và engine dùng
        // chung một gate (UI clear window khi user sửa provider).
        if (!builder.Services.Any(d => d.ServiceType == typeof(IProviderQuotaGate)))
            builder.Services.AddSingleton<IProviderQuotaGate, ProviderQuotaGate>();
        // Singleton (không factory): cache phải sống 1 lần/proxy container để event KeysChanged
        // attach đúng 1 lần; Dispose của container unsubscribe khi proxy dừng.
        builder.Services.AddSingleton<ClientKeyAuthCache>();
        builder.Services.AddSingleton<IRequestUsageSink, RequestUsageSink>();
        builder.Services.AddHostedService<DispatcherLoop>();
    }

    /// <summary>
    /// Primary handler cho client "upstream" (forward chat) — <see cref="SocketsHttpHandler.ConnectTimeout"/>
    /// đặt vô hạn theo chính sách timeout (2026-10-04): app → provider không có timeout,
    /// app không được tự cắt request; client ngắt thì <c>RequestAborted</c> cắt.
    /// Tách thành factory để test lock policy này.
    /// </summary>
    internal static SocketsHttpHandler CreateUpstreamHandler() => new()
    {
        Proxy = new RoundRobinWebProxy(),
        UseProxy = true,
        ConnectTimeout = Timeout.InfiniteTimeSpan,
        // Cloudflare/reverse proxy đóng connection idle sau ~60–100s — pooled connection
        // có thể đã bị server half-close trước khi ta viết request kế → RST giữa chừng
        // (lỗi mạng "chỉ thấy khi đi qua app" — app là client duy nhất giữ keep-alive pool).
        // CHỈ cắt connection pool ĐANG IDLE (dưới ngưỡng đóng của middle), không đụng
        // request đang hoạt động — policy timeout vô hạn (2026-10-04) giữ nguyên.
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
    };

    /// <summary>
    /// Đường dẫn sidecar binary — copy sang output bởi csproj (Windows TFM only);
    /// non-Windows → path không tồn tại → sidecar disabled, OpenCode free fail
    /// an toàn như trước khi có sidecar.
    /// </summary>
    private static string ResolveSidecarBinaryPath() =>
        Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", "opencode-proxy.exe");

    /// <summary>
    /// Gắn pipeline: auth middleware + endpoint. Gọi NGAY SAU <c>Build()</c>, TRƯỚC <c>StartAsync</c>.
    /// </summary>
    /// <param name="app">WebApplication vừa Build.</param>
    public static void ConfigurePipeline(WebApplication app)
    {
        app.UseMiddleware<ApiKeyMiddleware>();

        // Queue-first 3B (spec §2.1): validate → enqueue → chờ dispatcher → ghi response theo outcome
        app.MapPost("/v1/chat/completions",
            (HttpContext ctx, IRequestQueue queue, IExecutionList executions,
                ProxyRequestHandler handler, ILogService log, ITraceFeed trace,
                IApiMonitorStore monitor) =>
                RunQueueFirstAsync(ctx, queue, executions, handler, log, trace, monitor,
                    ProxyProtocols.Chat, ProxyEndpoint.Chat));

        // /v1/responses dùng chung runner — khác đúng protocol + endpoint flag (spec v1-responses §3.1)
        app.MapPost("/v1/responses",
            (HttpContext ctx, IRequestQueue queue, IExecutionList executions,
                ProxyRequestHandler handler, ILogService log, ITraceFeed trace,
                IApiMonitorStore monitor) =>
                RunQueueFirstAsync(ctx, queue, executions, handler, log, trace, monitor,
                    ProxyProtocols.Responses, ProxyEndpoint.Responses));

        MapEndpoints(app);
    }

    /// <summary>
    /// Runner queue-first dùng chung cho mọi endpoint (spec v1-responses §3.1):
    /// id → prepare (validate qua <paramref name="protocol"/>) → priority → pipe → enqueue →
    /// H1+Received → abort-register → stream loop → outcome → H4 → ghi response.
    /// Body là pure move của lambda chat Task 3B — hành vi chat không đổi, chat integration
    /// tests là gate hồi quy.
    /// </summary>
    /// <param name="protocol">Protocol của endpoint — quyết định validate/path/tee.</param>
    /// <param name="endpoint">Đích lưu trong <see cref="ProxyRequest"/> — dispatcher resolve protocol theo giá trị này.</param>
    internal static async Task RunQueueFirstAsync(HttpContext ctx, IRequestQueue queue,
        IExecutionList executions, ProxyRequestHandler handler, ILogService log, ITraceFeed trace,
        IApiMonitorStore monitor, IProxyProtocol protocol, ProxyEndpoint endpoint,
        Func<ProxyRequestAccepted, Task>? onAccepted = null,
        Action<ProxyRequest>? configureRequest = null)
    {
        // Sinh id TRƯỚC prepare — trả X-Request-Id để client đối chiếu với GET /v1/requests (spec §3.6)
        string id = ClientKeyItems.RequestIdOf(ctx) ?? RequestId.New();
        while (queue.Contains(id) || executions.Contains(id))
        {
            id = RequestId.New();
        }
        ctx.Response.Headers["X-Request-Id"] = id;
        ctx.Items[ClientKeyItems.RequestId] = id;

        var prepared = await handler.PrepareAsync(ctx, protocol);
        if (prepared is null)
            return; // validate fail — PrepareAsync đã ghi 400, chưa enqueue

        var priority = RequestPriorityParser.Parse(ctx.Request.Headers["X-Priority"].ToString());
        var request = new ProxyRequest(id, priority, prepared.ModelId, prepared.Body, ctx,
            endpoint);
        configureRequest?.Invoke(request);

        // Pipe PHẢI vào Items TRƯỚC Enqueue (spec §2.3, two-writer): slot trống thì
        // dispatcher có thể serve ngay — nếu key chưa publish, handler 2xx write thẳng
        // Response.Body trong khi endpoint viết keep-alive = framing corruption, cộng
        // Dictionary access không synchronized (happens-before qua lock của queue).
        // Header commit vẫn giữ SAU enqueue (spec §4.1 — enqueue fail không được gửi 200).
        Pipe? ssePipe = null;
        if (prepared.IsStream)
        {
            ssePipe = new Pipe();
            ctx.Items[SsePipeItems.Key] = ssePipe;
        }

        if (!queue.Enqueue(request))
        {
            // id vừa sinh nên gần như không xảy ra — không được nuốt im lặng
            log.Write(new LogEntry
            {
                Severity = LogSeverity.Warning,
                Category = LogCategory.Request,
                Message = $"Không enqueue được request {id}.",
                RequestId = id,
                ClientKeyId = ClientKeyItems.IdOf(ctx),
            });
            await ProxyRequestHandler.WriteErrorAsync(ctx, 500, "Internal server error",
                "server_error", null, null);
            return;
        }

        // H1 monitor: record vào ring tại đây (store fail-open — không try/catch ở call site);
        // đồng bộ với trace — request không qua enqueue (validate 400) không hiện trong monitor
        monitor.StartRequest(id, request.Model, prepared.Body);
        // ClientKeyId chỉ ở Received đầu (spec dashboard-stats §3.1) — G2 (HeadersSent) và
        // terminal không truyền: journal writer lấy ClientKeyId từ entry, tránh 2 nguồn sự thật
        trace.Publish(new TraceEvent(id, TraceStage.Received, request.Model,
            null, null, null, null, null, DateTimeOffset.Now,
            Priority: request.Priority,
            Endpoint: endpoint.ToString().ToLowerInvariant(),
            ClientKeyId: ClientKeyItems.IdOf(ctx)));
        if (onAccepted is not null)
        {
            await onAccepted(new ProxyRequestAccepted(prepared.IsStream, request.Model,
                ClientKeyItems.IdOf(ctx)));
        }

        // Đăng ký SAU Enqueue: dispatcher đã Take thì TryRemove false → serve tự cắt stream (spec §3.4)
        ctx.RequestAborted.Register(() =>
        {
            if (queue.TryRemove(id, out var removed))
            {
                log.Write(new LogEntry
                {
                    Severity = LogSeverity.Info,
                    Category = LogCategory.Request,
                    Message = $"Request {id} bị client ngắt khi đang chờ.",
                    RequestId = id,
                    ClientKeyId = ClientKeyItems.IdOf(ctx),
                });
                removed.Completion.TrySetResult(new DispatchOutcome.Cancelled());
            }
        });

        // Stream (spec early-headers §3.2): commit 200+event-stream NGAY sau enqueue —
        // client nhận head khi request còn trong queue; content/keep-alive/in-band error
        // do loop phía dưới forward qua pipe. Non-stream giữ nguyên đường cũ.
        DispatchOutcome outcome;
        long contentBytes = 0;   // CHỈ event bytes thật sự ghi xuống wire — keep-alive không đếm
        long upstreamBytes = 0;  // Mọi byte upstream nhận được, kể cả fragment chưa forward
        if (prepared.IsStream)
        {
            var pipe = ssePipe!; // đã publish vào Items TRƯỚC enqueue — xem comment trên
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/event-stream";
            // no-transform: chặn gzip/CDN nén-gom chunk — SSE phải tới client theo từng event
            // (giá trị "no-cache" đơn thuần không đủ: middleware nén vẫn buffer tới hết gzip window).
            ctx.Response.Headers.CacheControl = "no-cache, no-transform";
            // nginx/Caddy đọc header này để tắt proxy_buffering cho riêng response này — client
            // LAN nối thẳng Kestrel thì vô hại, có reverse proxy trước app thì mới cứu được stream.
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            try
            {
                await ctx.Response.StartAsync(ctx.RequestAborted);
                // StartAsync chỉ chạy OnStarting; head (Kestrel lẫn TestServer) chỉ thực sự
                // đi ở lần flush/complete đầu tiên — flush 0 byte tường minh để head tới
                // client khi request còn queued (đây là chính feature, không phải test-patch).
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                // G2: head đã commit 200 — đánh dấu cho trace (stream only; non-stream không có flush point)
                trace.Publish(new TraceEvent(id, TraceStage.Received, request.Model,
                    null, null, null, null, null, DateTimeOffset.Now, HeadersSent: true));
                (outcome, contentBytes, upstreamBytes) =
                    await RunStreamLoopAsync(ctx, pipe, request.Completion.Task);
            }
            catch (OperationCanceledException)
            {
                // Client ngắt trước khi header commit — Register/Dispatcher đã set outcome;
                // bỏ pipe khỏi Items để nhánh ghi đi đường non-stream như cũ
                ctx.Items.Remove(SsePipeItems.Key);
                ssePipe = null;
                outcome = await request.Completion.Task;
            }
        }
        else
        {
            outcome = await request.Completion.Task;
        }

        // Publish tại đây (TRƯỚC khối ghi response): viết response có thể nổ
        // (client ngắt giữa passthrough) — nếu publish sau thì circle terminal bị mồ côi.
        var (stage, success, status) = ClassifyOutcome(outcome);
        // Handled: status upstream thật đã ghi vào ctx.Response trước khi stream — H4 phải
        // mang status cuối (spec api-monitor §3.1: Status = HTTP status trả về; monitor
        // cần 200 cho record Done). ClassifyOutcome không nắm ctx nên trả null cho Handled.
        if (outcome is DispatchOutcome.Handled)
            status = ctx.Response.StatusCode;
        // Override đỏ #7 (spec early-headers §4.3): stream chết TRƯỚC khi có byte content
        // nào (Aborted, 0 contentBytes, client còn nối) = lỗi server, không phải client
        // ngắt — row đỏ status 500 dù wire là 200.
        if (prepared.IsStream && upstreamBytes == 0 && outcome is DispatchOutcome.Aborted
            && !ctx.RequestAborted.IsCancellationRequested)
        {
            stage = TraceStage.Finished;
            success = false;
            status = 500;
        }
        // FailureKind "network" cho stream chết khi client còn nối (#7 contentBytes=0 và
        // #8 contentBytes>0 — cả hai đều upstream/network, KHÔNG phải client cancel): journal
        // ghi Error/network thay vì Cancelled để stats ErrorRate không nuốt lỗi. Monitor không
        // đổi (store không đọc FailureKind của terminal). Client cancel thật → null như cũ.
        var failureKind = prepared.IsStream && outcome is DispatchOutcome.Aborted
            && !ctx.RequestAborted.IsCancellationRequested
            ? "network"
            : null;
        trace.Publish(new TraceEvent(id, stage, prepared.ModelId,
            null, null, status, success, failureKind, DateTimeOffset.Now));

        if (ssePipe is not null)
        {
            // Head đã commit 200 — lỗi sau đó là event in-band, không phải status HTTP
            // (spec early-headers §3.5). OCE khi write (client vừa chết) được phép
            // propagate: publish H4 đã chạy TRƯỚC write, giống hành vi passthrough cũ.
            switch (outcome)
            {
                case DispatchOutcome.Error inBandError:
                    await WriteInBand(ctx, SseErrorEvent.Error(inBandError.Status,
                        inBandError.Message, inBandError.Type, inBandError.Param,
                        inBandError.Code));
                    break;
                case DispatchOutcome.Passthrough inBandPassthrough:
                    await WriteInBand(ctx, SseErrorEvent.Passthrough(inBandPassthrough.Status,
                        inBandPassthrough.Body, inBandPassthrough.RetryAfterHeader));
                    break;
                case DispatchOutcome.Blocked inBandBlocked:
                    // Không xảy ra ở luồng thường (403 tới trước flush head 200) — nếu có, ghi
                    // nguyên 403 vào stream để client không bị cắt im lặng (không nuốt outcome)
                    await WriteInBand(ctx, SseErrorEvent.Passthrough(inBandBlocked.Status,
                        inBandBlocked.Body, null));
                    break;
                case DispatchOutcome.Retryable or DispatchOutcome.Fatal:
                    // Dispatcher đã convert Retryable/Fatal → Passthrough/Error (spec §2.2) — tới đây là bug
                    log.Write(new LogEntry
                    {
                        Severity = LogSeverity.Error,
                        Category = LogCategory.Request,
                        Message = $"Outcome nội bộ (Retryable/Fatal) lọt tới endpoint request {id}.",
                        RequestId = id,
                        ClientKeyId = ClientKeyItems.IdOf(ctx),
                    });
                    await WriteInBand(ctx, SseErrorEvent.ServerFault());
                    break;
                case DispatchOutcome.Cancelled when !ctx.RequestAborted.IsCancellationRequested:
                    // Huỷ qua control API (client còn kết nối) — ghi log + event request_cancelled (spec §5)
                    log.Write(new LogEntry
                    {
                        Severity = LogSeverity.Info,
                        Category = LogCategory.Request,
                        Message = $"Đã huỷ request {id} (đang chờ), model {prepared.ModelId}.",
                        RequestId = id,
                        ClientKeyId = ClientKeyItems.IdOf(ctx),
                    });
                    await WriteInBand(ctx, SseErrorEvent.Cancelled());
                    break;
                case DispatchOutcome.Aborted when upstreamBytes == 0
                    && !ctx.RequestAborted.IsCancellationRequested:
                    // Upstream chết trước tee, chưa byte nào tới client — fault in-band (#7)
                    // Điểm #3 (spec §4.3): breadcrumb "sự thật trên wire" — ghi TRƯỚC WriteInBand để còn
                    // dấu vết nếu chính WriteInBand ném (head 200 đã commit từ trước, hết fallback
                    // status); Warning (không Error) đúng D1; mệnh đề `when` ở trên đã giới hạn
                    // nhánh này cho client CÒN nối (D4), log không chạy sau khi client đã ngắt
                    try
                    {
                        log.Write(new LogEntry
                        {
                            Severity = LogSeverity.Warning,
                            Category = LogCategory.Request,
                            Message = $"Stream chết trước khi có byte content nào — trả in-band server_error (request {id}).",
                            RequestId = id,
                            ClientKeyId = ClientKeyItems.IdOf(ctx),
                        });
                    }
                    catch
                    {
                        // Nuốt chủ đích: LogService.Write fail-closed (dispose khi app đóng,
                        // SQLite locked/disk-full) — breadcrumb mất được, event in-band tới client mất không được
                    }
                    await WriteInBand(ctx, SseErrorEvent.ServerFault());
                    break;
                case DispatchOutcome.Aborted aborted when aborted.TerminalWaitTimedOut
                    && upstreamBytes > 0 && !ctx.RequestAborted.IsCancellationRequested:
                    try
                    {
                        log.Write(new LogEntry
                        {
                            Severity = LogSeverity.Warning,
                            Category = LogCategory.Request,
                            Message = $"Stream chết sau {contentBytes} byte content — trả in-band timeout_waiting_for_terminal (request {id}).",
                            RequestId = id,
                            ClientKeyId = ClientKeyItems.IdOf(ctx),
                        });
                    }
                    catch
                    {
                        // Chẩn đoán không được chặn event lỗi tới client.
                    }
                    await WriteInBand(ctx, SseErrorEvent.TerminalWaitTimeout());
                    break;
                case DispatchOutcome.Aborted when upstreamBytes > 0
                    && !ctx.RequestAborted.IsCancellationRequested:
                    // Upstream cắt giữa chừng (HttpIOException mid-SSE) — client đang đọc
                    // phải biết stream cụt để discard tool-call partial, không parse JSON hụt;
                    // đảo ngược chủ đích "đóng im lặng" của b0b3ae7 ở wire, monitor giữ vàng
                    // Điểm #3 (spec §4.3): breadcrumb "sự thật trên wire" — ghi TRƯỚC WriteInBand để còn
                    // dấu vết nếu chính WriteInBand ném (head 200 đã commit từ trước, hết fallback
                    // status); Warning (không Error) đúng D1; mệnh đề `when` ở trên đã giới hạn
                    // nhánh này cho client CÒN nối (D4), log không chạy sau khi client đã ngắt
                    try
                    {
                        log.Write(new LogEntry
                        {
                            Severity = LogSeverity.Warning,
                            Category = LogCategory.Request,
                            Message = $"Stream chết sau {contentBytes} byte content — trả in-band upstream_disconnected (request {id}).",
                            RequestId = id,
                            ClientKeyId = ClientKeyItems.IdOf(ctx),
                        });
                    }
                    catch
                    {
                        // Nuốt chủ đích: LogService.Write fail-closed (dispose khi app đóng,
                        // SQLite locked/disk-full) — breadcrumb mất được, event in-band tới client mất không được
                    }
                    await WriteInBand(ctx, SseErrorEvent.UpstreamLostMidStream());
                    break;
                // Handled / Cancelled+client-abort / Aborted do client ngắt: không ghi gì —
                // content đã forward, hoặc kết nối đã đóng (row vàng Canceled qua H4)
            }
        }
        else if (outcome is DispatchOutcome.Error error)
        {
            await ProxyRequestHandler.WriteErrorAsync(ctx, error.Status, error.Message,
                error.Type, error.Param, error.Code);
        }
        else if (outcome is DispatchOutcome.Passthrough passthrough)
        {
            // Ghi nguyên response cuối — byte passthrough không JSON wrap (spec 3C §3.3);
            // Retry-After copy lại cho client (§3.6)
            ctx.Response.StatusCode = passthrough.Status;
            if (passthrough.ContentType is not null)
                ctx.Response.ContentType = passthrough.ContentType;
            if (passthrough.RetryAfterHeader is not null)
                ctx.Response.Headers["Retry-After"] = passthrough.RetryAfterHeader;
            await ctx.Response.Body.WriteAsync(passthrough.Body, ctx.RequestAborted);
        }
        else if (outcome is DispatchOutcome.Blocked blockedOutcome)
        {
            // IP-abuse 403 tới endpoint khi proxy/exit đã kiệt: client phải thấy NGUYÊN
            // 403 upstream (không JSON wrap, không Retry-After — outcome không mang header đó;
            // request sau trong window nhận Retry-After đếm ngược qua nhánh Passthrough)
            ctx.Response.StatusCode = blockedOutcome.Status;
            if (blockedOutcome.ContentType is not null)
                ctx.Response.ContentType = blockedOutcome.ContentType;
            await ctx.Response.Body.WriteAsync(blockedOutcome.Body, ctx.RequestAborted);
        }
        else if (outcome is DispatchOutcome.Retryable or DispatchOutcome.Fatal)
        {
            // Dispatcher đã convert Retryable/Fatal → Passthrough/Error (spec §2.2) — tới đây là bug
            log.Write(new LogEntry
            {
                Severity = LogSeverity.Error,
                Category = LogCategory.Request,
                Message = $"Outcome nội bộ (Retryable/Fatal) lọt tới endpoint request {id}.",
                RequestId = id,
                ClientKeyId = ClientKeyItems.IdOf(ctx),
            });
            await ProxyRequestHandler.WriteErrorAsync(ctx, 500, "Internal server error",
                "server_error", null, null);
        }
        else if (outcome is DispatchOutcome.Cancelled
                 && !ctx.RequestAborted.IsCancellationRequested)
        {
            // Huỷ qua control API (client còn kết nối) — ghi log + 400 request_cancelled (spec §5)
            log.Write(new LogEntry
            {
                Severity = LogSeverity.Info,
                Category = LogCategory.Request,
                Message = $"Đã huỷ request {id} (đang chờ), model {prepared.ModelId}.",
                RequestId = id,
                ClientKeyId = ClientKeyItems.IdOf(ctx),
            });
            await ProxyRequestHandler.WriteErrorAsync(ctx, 400, "Request cancelled.",
                "invalid_request_error", null, "request_cancelled");
        }
        // Handled / Aborted / Cancelled do client ngắt: response đã ghi hoặc kết nối đã đóng

        static Task WriteInBand(HttpContext ctx, byte[] evt) =>
            ctx.Response.Body.WriteAsync(evt, ctx.RequestAborted).AsTask();
    }

    private static void MapEndpoints(WebApplication app)
    {
        // /health mở luôn (middleware bỏ qua path này) — monitor/ping bên ngoài dùng
        app.MapGet("/health", () => Results.Json(new { status = "ok" }));

        // Danh sách model đã bật, đúng shape OpenAI /v1/models để client không cần phân biệt
        app.MapGet("/v1/models", async (HttpContext http) =>
        {
            var factory = http.RequestServices
                .GetRequiredService<IDbContextFactory<RouterBalancingDbContext>>();
            using var db = factory.CreateDbContext();
            var modelRows = await db.Models.AsNoTracking()
                .Where(m => m.Enabled)
                .OrderBy(m => m.Id)
                .Select(m => new
                {
                    m.Id,
                    ModelId = m.ModelId,
                    Created = m.CreatedAt.ToUnixTimeSeconds(),
                    OwnedBy = m.Provider != null ? m.Provider.Name : "unknown",
                    m.ContextWindow,
                })
                .ToListAsync(http.RequestAborted);

            // Capability (Task 4): đọc qua IModelCapabilityReader — một query/bảng cho mọi model,
            // không đọc cột capability cũ trên Models. Model chưa có fact → Empty → mọi flag
            // null = "chưa rõ" (KHÔNG phải false); key luôn tồn tại để client phân biệt.
            var capabilityViews = await http.RequestServices
                .GetRequiredService<IModelCapabilityReader>()
                .ReadManyAsync(modelRows.Select(m => m.Id).ToList(), http.RequestAborted);

            var models = modelRows.Select(row =>
            {
                capabilityViews.TryGetValue(row.Id, out var view);
                return new
                {
                    id = row.ModelId,
                    // @object: keyword 'object' không đặt được thẳng làm tên member — JSON vẫn ra "object"
                    @object = "model",
                    created = row.Created,
                    owned_by = row.OwnedBy,
                    capabilities = new
                    {
                        context_window = row.ContextWindow,
                        vision = view?.Vision,
                        audio = view?.AudioInput,
                        video = view?.VideoInput,
                        thinking = view?.Reasoning,
                        tools = view?.Tools,
                    },
                };
            }).ToList();

            // Quyết định #10 (design 2026-09-25): client chọn combo qua trường `model` —
            // combo phải có trong list để client (opencode...) phát hiện trước khi gọi chat.
            // Combo không có cờ Enabled (khác Model) nên trả toàn bộ, xếp sau model trực tiếp.
            var comboRows = await db.Combos.AsNoTracking()
                .OrderBy(c => c.Id)
                .Select(c => new { c.Id, Name = c.Name, Created = c.CreatedAt.ToUnixTimeSeconds() })
                .ToListAsync(http.RequestAborted);

            // 1 call / request: ComputeAllAsync tự memoize theo combo Id trong call —
            // tránh N query lẻ tẻ khi list combo dài
            var comboCaps = await http.RequestServices
                .GetRequiredService<IComboCapabilityCalculator>()
                .ComputeAllAsync(http.RequestAborted);

            var combos = comboRows.Select(row =>
            {
                // Combo không có trong dict (dữ liệu thay đổi giữa 2 query) → toàn null
                // = "chưa rõ", không crash
                comboCaps.TryGetValue(row.Id, out var caps);
                return new
                {
                    id = row.Name,
                    @object = "model",
                    created = row.Created,
                    owned_by = "combo",
                    // Cả 6 field nullable, serialize tường minh cả null — client phân biệt
                    // false (đã rõ không hỗ trợ) vs null (chưa rõ), spec D2.
                    // tools = null cố định: ComboCapabilities (giữ nguyên, Task 4) không tính
                    // tools — giữ shape đồng nhất với model entry để Concat dùng cùng anonymous type.
                    capabilities = new
                    {
                        context_window = caps?.ContextWindow,
                        vision = caps?.Vision,
                        audio = caps?.Audio,
                        video = caps?.Video,
                        thinking = caps?.Thinking,
                        tools = (bool?)null,
                    },
                };
            }).ToList();

            return Results.Json(new { @object = "list", data = models.Concat(combos).ToList() });
        });

        // Snapshot request đang chờ + đang phục vụ (spec §3.5) — đọc 2 nguồn trong 1 lần,
        // KHÔNG đồng bộ hóa: id có thể chuyển state giữa 2 lần đọc, cancel tự chịu 404/409
        app.MapGet("/v1/requests", (IRequestQueue queue, IExecutionList executions) =>
        {
            var now = DateTimeOffset.UtcNow;
            var queued = queue.Snapshot().Select(r => new
            {
                id = r.Id,
                state = "queued",
                priority = SnapshotPriority(r.Priority),
                model = r.Model,
                provider = (string?)null,
                account = (string?)null,
                enqueuedAt = r.EnqueuedAt,
                startedAt = (DateTimeOffset?)null,
                elapsedMs = (long)(now - r.EnqueuedAt).TotalMilliseconds,
                cancelable = true,
            });
            var serving = executions.Snapshot().Select(e => new
            {
                id = e.RequestId,
                state = "serving",
                priority = SnapshotPriority(e.Priority),
                model = e.Model,
                provider = (string?)e.ProviderName,
                account = string.IsNullOrEmpty(e.AccountName) ? null : e.AccountName,
                enqueuedAt = e.EnqueuedAt,
                startedAt = (DateTimeOffset?)e.StartedAt,
                elapsedMs = (long)(now - e.StartedAt).TotalMilliseconds,
                cancelable = false,
            });

            return Results.Json(new { requests = queued.Concat(serving).ToList() });
        });

        // Chỉ huỷ được request còn trong queue (spec §3.4): 200 / 409 / 404
        app.MapPost("/v1/requests/{id}/cancel", async (string id, HttpContext ctx,
            IRequestCancelService cancelSvc) =>
        {
            // TryRemove atomic với Take — logic nằm trong IRequestCancelService (spec §5.1);
            // thắng thì 200, thua thì rơi vào nhánh 409/404
            switch (cancelSvc.Cancel(id))
            {
                case RequestCancelResult.Cancelled:
                    await Results.Json(new { cancelled = true }).ExecuteAsync(ctx);
                    break;
                case RequestCancelResult.NotCancellable:
                    await ProxyRequestHandler.WriteErrorAsync(ctx, 409,
                        $"The request '{id}' is not cancellable", "invalid_request_error", null,
                        "not_cancellable");
                    break;
                // NotRunning không tới được từ service (nó không biết trạng thái host) —
                // gộp NotFound để switch exhaustive, tránh rơi ra ngoài khi enum thêm giá trị
                case RequestCancelResult.NotFound:
                case RequestCancelResult.NotRunning:
                    await ProxyRequestHandler.WriteErrorAsync(ctx, 404,
                        $"The request '{id}' does not exist", "invalid_request_error", null,
                        "request_not_found");
                    break;
            }
        });
    }

    /// <summary>
    /// Chuyển outcome của endpoint sang (stage, success, status) cho trace event H4.
    /// </summary>
    internal static (TraceStage Stage, bool? Success, int? Status) ClassifyOutcome(DispatchOutcome outcome) =>
        outcome switch
        {
            DispatchOutcome.Handled => (TraceStage.Finished, true, null),
            DispatchOutcome.Passthrough p => (TraceStage.Finished, p.Status < 400, p.Status),
            DispatchOutcome.Error e => (TraceStage.Finished, false, e.Status),
            DispatchOutcome.Cancelled => (TraceStage.Canceled, null, null),
            DispatchOutcome.Aborted => (TraceStage.Canceled, null, null),
            // Blocked tới endpoint = proxy/exit đã kiệt, client nhận nguyên 403 (dispatcher đã
            // chặn exit + mở gate trước khi hoàn tất) — trace ghi như Passthrough lỗi
            DispatchOutcome.Blocked b => (TraceStage.Finished, false, b.Status),
            // Retryable/Fatal là tín hiệu nội bộ — dispatcher đã convert trước khi outcome
            // về endpoint, nên 2 nhánh này chỉ là bug-path defensive (không được nuốt im lặng
            // nếu invariant vỡ): map theo status (null = lỗi mạng) để trace vẫn ghi được.
            DispatchOutcome.Retryable r => (TraceStage.Finished, false, r.Status),
            DispatchOutcome.Fatal f => (TraceStage.Finished, false, f.Status),
            // DispatchOutcome public abstract — subclass thêm sau này (ngoài assembly) không
            // cần sửa chỗ này: map an toàn là finished + failed + không status, không nuốt event
            _ => (TraceStage.Finished, false, null),
        };

    /// <summary>
    /// Chu kỳ keep-alive SSE — LLM first-token có thể hàng chục giây; dòng comment giữ
    /// kết nối sống qua proxy/client timeout (spec early-headers §3.4).
    /// </summary>
    private const int KeepAliveIntervalMs = 5000;

    /// <summary>Frame SSE comment — parser bỏ qua, chỉ có tác dụng đẩy byte trên wire.</summary>
    private static readonly byte[] KeepAliveComment = ": keep-alive\n\n"u8.ToArray();

    private const int MaxPendingEventBytes = 1024 * 1024;

    /// <summary>
    /// Forward pipe → Response.Body theo event boundary: fragment ở lại pending nên keep-alive
    /// luôn bắt đầu tại boundary. Outcome về thì complete writer và drain phần còn lại;
    /// graceful tail được flush, abnormal tail bị loại trước khi caller append in-band error.
    /// </summary>
    /// <param name="ctx">Context đã commit head 200+event-stream (flush point ở caller).</param>
    /// <param name="pipe">Pipe handler 2xx dùng làm dest tee.</param>
    /// <param name="completion">Task outcome của request — endpoint là người chờ duy nhất.</param>
    /// <returns>Outcome, byte event thật sự ghi xuống wire và tổng byte upstream đã nhận.</returns>
    internal static async Task<(DispatchOutcome Outcome, long ContentBytes, long UpstreamBytes)> RunStreamLoopAsync(
        HttpContext ctx, Pipe pipe, Task<DispatchOutcome> completion)
    {
        var ct = ctx.RequestAborted;
        var readTask = pipe.Reader.ReadAsync(ct).AsTask();
        long contentBytes = 0;
        long upstreamBytes = 0;
        using var pending = new MemoryStream();
        try
        {
            while (true)
            {
                var delayTask = Task.Delay(KeepAliveIntervalMs, ct);
                var winner = await Task.WhenAny(readTask, delayTask, completion);
                // Delay thua cuộc bị WhenAny bỏ rơi — observe để finalizer không ném lại
                // khi ct hủy (mỗi vòng lặp tạo delay mới, chỉ winner được await)
                TaskObservation.ObserveFailure(delayTask);
                if (winner == completion)
                    break;
                if (winner == readTask)
                {
                    var result = await readTask;
                    if (result.Buffer.Length > 0)
                    {
                        foreach (var segment in result.Buffer)
                        {
                            upstreamBytes += segment.Length;
                            pending.Write(segment.Span);
                        }
                        await FlushCompleteEventsAsync(pending, ctx.Response.Body,
                            () => contentBytes, value => contentBytes = value, ct);
                        EnsurePendingWithinCap(pending);
                        pipe.Reader.AdvanceTo(result.Buffer.End);
                    }
                    else
                    {
                        pipe.Reader.AdvanceTo(result.Buffer.Start);
                    }
                    if (result.IsCompleted)
                    {
                        // Re-arm bằng read không-cancel để drain phần cuối sau khi writer complete.
                        readTask = pipe.Reader.ReadAsync(CancellationToken.None).AsTask();
                        break;
                    }
                    readTask = pipe.Reader.ReadAsync(ct).AsTask();
                }
                else
                {
                    // Pending chưa từng rồi endpoint nên wire luôn ở event boundary.
                    await ctx.Response.Body.WriteAsync(KeepAliveComment, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Client ngắt giữa loop: Register/Dispatcher LUÔN set outcome khi abort —
            // await completion không deadlock (đó là lý do abort không cần timeout ở đây)
            return (await completion, contentBytes, upstreamBytes);
        }
        finally
        {
            // readTask pending gắn với ct có thể fault (OCE qua ValueTaskSourceAsTask) SAU khi
            // thoát — đặc biệt ở nhánh OCE phía trên (write ném trước khi read kịp xong). Không
            // observe thì finalizer ném lại AggregateException làm sập tiến trình (lỗi 2026-10-19).
            // Nhánh drain bên dưới await lại chính task này — Task cho phép đọc kết quả nhiều lần.
            TaskObservation.ObserveFailure(readTask);
        }

        // Completion về: endpoint là completer duy nhất của pipe (handler không Complete).
        // readTask đang pending sẽ về cùng buffer cuối khi writer complete — PHẢI await lại
        // task đó (không ReadAsync mới: một Reader không cho hai ReadAsync đồng thời).
        pipe.Writer.Complete();
        // Drain PHẢI ghi nốt buffer còn lại và cộng contentBytes: Aborted mid-content tới đây
        // khi pipe còn byte chưa forward (dispatcher set Aborted sau khi handler ném) —
        // bỏ qua drain thì contentBytes==0 → nhầm in-band #7 thay vì im lặng #8.
        while (true)
        {
            try
            {
                var result = await readTask;
                if (result.Buffer.Length > 0)
                {
                    foreach (var segment in result.Buffer)
                    {
                        upstreamBytes += segment.Length;
                        pending.Write(segment.Span);
                    }
                    await FlushCompleteEventsAsync(pending, ctx.Response.Body,
                        () => contentBytes, value => contentBytes = value, CancellationToken.None);
                    EnsurePendingWithinCap(pending);
                }
                pipe.Reader.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted)
                    break;
                readTask = pipe.Reader.ReadAsync(CancellationToken.None).AsTask();
            }
            catch (Exception ex) when (ex is not UpstreamStreamDiedException)
            {
                // Client đã chết lúc drain: giữ classification hiện có, không propagate lỗi ghi.
                break;
            }
        }
        var outcome = await completion;
        if (outcome is DispatchOutcome.Handled && pending.Length > 0)
        {
            // EOF cũng dispatch event cuối dù chưa có blank line; outcome Handled chỉ có khi
            // protocol đã xác nhận terminal hợp lệ nên tail này không phải fragment bị loại.
            await ctx.Response.Body.WriteAsync(pending.GetBuffer().AsMemory(0, (int)pending.Length),
                CancellationToken.None);
            contentBytes += pending.Length;
        }
        return (outcome, contentBytes, upstreamBytes);
    }

    private static async Task FlushCompleteEventsAsync(MemoryStream pending, Stream destination,
        Func<long> getContentBytes, Action<long> setContentBytes, CancellationToken ct)
    {
        var boundaryEnd = LastEventBoundaryEnd(pending.GetBuffer().AsSpan(0, (int)pending.Length));
        if (boundaryEnd <= 0) return;

        await destination.WriteAsync(pending.GetBuffer().AsMemory(0, boundaryEnd), ct);
        setContentBytes(getContentBytes() + boundaryEnd);

        var remaining = pending.GetBuffer().AsSpan(boundaryEnd,
            (int)pending.Length - boundaryEnd).ToArray();
        pending.SetLength(0);
        pending.Write(remaining);
    }

    private static int LastEventBoundaryEnd(ReadOnlySpan<byte> buffer)
    {
        var boundaryEnd = 0;
        var previousEndingEnd = -1;
        for (var i = 0; i < buffer.Length;)
        {
            var endingLength = LineEndingLength(buffer, i);
            if (endingLength == 0)
            {
                previousEndingEnd = -1;
                i++;
                continue;
            }

            // Hai line ending liền nhau tạo blank line; CRLF được coi là một ending duy nhất.
            if (previousEndingEnd == i)
                boundaryEnd = i + endingLength;
            i += endingLength;
            previousEndingEnd = i;
        }
        return boundaryEnd;
    }

    private static int LineEndingLength(ReadOnlySpan<byte> buffer, int index)
    {
        if (buffer[index] == (byte)'\n') return 1;
        if (buffer[index] != (byte)'\r') return 0;
        // CR cuối buffer phải chờ byte kế tiếp để phân biệt CR độc lập với CRLF;
        // nếu flush sớm, LF ở chunk sau có thể bị drop hoặc keep-alive chen giữa CRLF.
        if (index + 1 >= buffer.Length) return 0;
        return buffer[index + 1] == (byte)'\n' ? 2 : 1;
    }

    private static void EnsurePendingWithinCap(MemoryStream pending)
    {
        if (pending.Length <= MaxPendingEventBytes) return;
        throw new UpstreamStreamDiedException(
            new InvalidDataException("pending SSE event exceeds 1 MiB"), TimeSpan.Zero);
    }

    /// <summary>
    /// Snapshot map ngược vocab input: Highest → "max" (không phải "highest") để client
    /// gửi thẳng giá trị này lại làm <c>X-Priority</c> — parser chỉ nhận high/max (chốt kỹ thuật §10).
    /// </summary>
    private static string SnapshotPriority(RequestPriority priority) => priority switch
    {
        RequestPriority.Highest => "max",
        RequestPriority.High => "high",
        _ => "normal",
    };
}
