using System.Net;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RouterBalancing.Core.Dataset;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Proxies;
using RouterBalancing.Core.Security;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Stats;
using RouterBalancing.Core.Storage;
using RouterBalancing.Core.Update;

namespace RouterBalancing.Core.Server;

/// <inheritdoc cref="IProxyHost"/>
public sealed class ProxyHost : IProxyHost, IAsyncDisposable
{
    private readonly IAppSettingsService _settings;
    private readonly ILogService _log;
    private readonly IDbContextFactory<RouterBalancingDbContext> _db;
    private readonly ISecretProtector _protector;
    private readonly IClientKeyService _clientKeys;
    private readonly IProxyPool _pool;
    private readonly ITraceFeed _trace;
    private readonly IApiMonitorStore _monitor;
    private readonly IDatasetSink _dataset;
    private readonly DrainGate _drain;
    private readonly IProviderQuotaGate _quotaGate;
    private readonly string _snapshotPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WebApplication? _app;
    private bool _disposed;

    public int? Port { get; private set; }

    public bool IsRunning => _app is not null;

    public event Action? StateChanged;

    public ProxyHost(IAppSettingsService settings, ILogService log, IDbContextFactory<RouterBalancingDbContext> db,
        ISecretProtector protector, IClientKeyService clientKeys, IProxyPool pool, ITraceFeed trace,
        IApiMonitorStore monitor, IDatasetSink dataset, IRequestJournalWriter journalWriter, DrainGate drainGate,
        IProviderQuotaGate quotaGate, string? snapshotPath = null)
    {
        _settings = settings;
        _log = log;
        _db = db;
        _protector = protector;
        _clientKeys = clientKeys;
        _pool = pool;
        _trace = trace;
        _monitor = monitor;
        _dataset = dataset;
        _drain = drainGate;
        _quotaGate = quotaGate;
        _snapshotPath = snapshotPath ?? StoragePathProvider.GetQueueSnapshotPath();
        // eager-create singleton (mirror ITraceFeed) — writer tự subscribe feed trong ctor,
        // không endpoint nào inject IRequestJournalWriter nên resolve tại đây
        _ = journalWriter;
    }

    /// <summary>
    /// Bind Kestrel: LAN tắt → loopback (chỉ máy này); LAN bật → mọi interface (D-C2).
    /// Tách static để unit test 2 nhánh không cần mở socket.
    /// </summary>
    public static IPAddress ResolveBindAddress(bool lanAccess) =>
        lanAccess ? IPAddress.Any : IPAddress.Loopback;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_app is not null) return;

            var preferred = _settings.Port;
            var port = PortSelector.FindAvailable(preferred);
            if (port != preferred)
            {
                _log.Warn($"Port {preferred} đang bị chiếm — chuyển sang port {port}.");
            }

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(_settings);
            builder.Services.AddSingleton(_log);
            builder.Services.AddSingleton(_db);
            builder.Services.AddSingleton(_clientKeys);
            // Cùng instance với MAUI container — UI đọc đúng feed pipeline proxy đang ghi
            builder.Services.AddSingleton(_trace);
            // Cùng instance với MAUI container — panel API Monitor đọc đúng store hooks ghi vào
            builder.Services.AddSingleton(_monitor);
            // Cùng instance với MAUI container — UI Settings đọc Stats/Changed của ĐÚNG sink mà
            // ProxyRequestHandler Capture vào (spec dataset §7.6/§7.7); App dispose cùng instance này
            // khi process thoát để flush dòng cuối
            builder.Services.AddSingleton(_dataset);
            // Cùng instance với MAUI container — UpdateCoordinator BeginDrain/CancelDrain
            // phải pause/resume đúng DispatcherLoop đang chạy trong proxy container này
            builder.Services.AddSingleton(_drain);
            // Cùng instance với UI container — UI xóa window quota khi user sửa provider/tài
            // khoản/proxy gán cho provider; DispatcherLoop trong container này là bên mở window.
            builder.Services.AddSingleton(_quotaGate);
            builder.WebHost.ConfigureKestrel(options =>
                options.Listen(ResolveBindAddress(_settings.LanAccess), port));

            ProxyApp.ConfigureServices(builder, _protector, _pool);
            var app = builder.Build();
            ProxyApp.ConfigurePipeline(app);

            // LEGACY-ONLY restore. Generational Owner/Keeper không đi qua ProxyHost này;
            // request Pending được chuyển bằng WithdrawPending với EverDispatched=false.
            // Restore snapshot trước StartAsync: DispatcherLoop (BackgroundService) chưa chạy
            // nên không tranh Take; RestoreAsync tự xoá file đã thấy (spec §8). Lỗi đọc file
            // đã được nuốt trong restorer — chỉ lỗi hiếm (đĩa đầy…) mới nổ ra ngoài.
            await app.Services.GetRequiredService<QueueSnapshotRestorer>()
                .RestoreAsync(_snapshotPath, cancellationToken);

            // StartAsync có thể thất bại thật (port bị đánh cắp giữa FindAvailable và
            // Listen, hoặc ct hủy) — nếu không dispose thì service provider/socket rò rỉ
            // và lần thử sau kế thừa state hỏng. State chỉ cập nhật khi start thành công.
            try
            {
                await app.StartAsync(cancellationToken);
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }

            _app = app;
            Port = port;
            var lanUrls = _settings.LanAccess ? LanUrlProvider.GetUrls(port) : [];
            _log.Info(lanUrls.Count == 0
                ? $"Proxy server đang chạy tại http://127.0.0.1:{port}/"
                : $"Proxy server đang chạy tại http://127.0.0.1:{port}/ — LAN: {string.Join(", ", lanUrls)}");
            StateChanged?.Invoke();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_app is null) return;
            var app = _app;

            // Bắt lỗi StopAsync (vd. ct hủy) để DisposeAsync vẫn chạy: nếu bỏ qua dispose
            // thì socket giữ nguyên port, Port/IsRunning sai lệch với XML doc của IProxyHost
            // và lần StartAsync sau không bind được. State chỉ xóa sau khi dispose xong.
            Exception? stopFailure = null;
            try
            {
                await app.StopAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                stopFailure = ex;
            }

            await app.DisposeAsync();
            // Proxy stop → purge feed: skeleton UI về idle, không giữ node của phiên đã dừng (spec §6)
            _trace.PurgeAll();
            _app = null;
            Port = null;
            _log.Info("Proxy server đã dừng.");
            StateChanged?.Invoke();

            if (stopFailure is not null)
            {
                ExceptionDispatchInfo.Capture(stopFailure).Throw();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        await StopAsync(cancellationToken);
        await StartAsync(cancellationToken);
    }

    public IReadOnlyList<QueuedTraceItem> QueuedSnapshot()
    {
        // Capture local: StopAsync dispose + set null song song — đọc field 2 lần
        // có thể vướng instance vừa bị dispose
        var app = _app;
        if (app is null)
            return [];
        return app.Services.GetRequiredService<IRequestQueue>().Snapshot()
            .Select(r => new QueuedTraceItem(r.Id, r.Model))
            .ToList();
    }

    public RequestCancelResult CancelRequest(string id)
    {
        // Queue chỉ sống trong container DI của proxy — MAUI không có đường HTTP tới
        // cancel endpoint, bridge qua app.Services đúng pattern QueuedSnapshot (spec §5.1).
        // Capture local như QueuedSnapshot: StopAsync dispose + set null song song.
        var app = _app;
        if (app is null)
            return RequestCancelResult.NotRunning;
        return app.Services.GetRequiredService<IRequestCancelService>().Cancel(id);
    }

    public QueuedRequestInfo? TryGetQueued(string id)
    {
        // Capture local như CancelRequest: StopAsync dispose + set null song song.
        var app = _app;
        if (app is null)
            return null;
        return app.Services.GetRequiredService<IRequestQueue>().Snapshot()
            .Where(r => r.Id == id)
            .Select(r => new QueuedRequestInfo(r.Id, r.Model, r.Priority))
            .FirstOrDefault();
    }

    public RequestPriorityResult SetRequestPriority(string id, RequestPriority priority)
    {
        // Bridge qua app.Services đúng pattern CancelRequest — nguồn sự thật
        // IRequestPriorityService (cùng IRequestQueue.SetPriority với HTTP-less UI path).
        var app = _app;
        if (app is null)
            return RequestPriorityResult.NotRunning;
        return app.Services.GetRequiredService<IRequestPriorityService>().SetPriority(id, priority);
    }

    public int GetTotalInFlight()
    {
        // Capture local như QueuedSnapshot: StopAsync dispose + set null song song.
        var app = _app;
        if (app is null)
            return 0;
        return app.Services.GetRequiredService<IExecutionList>().TotalInFlight;
    }

    public async Task<bool> TryWriteQueueSnapshotAsync()
    {
        // Bridge qua app.Services đúng pattern QueuedSnapshot — queue chỉ sống trong
        // container DI của proxy, coordinator MAUI không có đường đọc trực tiếp.
        // Coordinator chỉ gọi khi IsRunning (spec §9.2); nhánh null dưới đây là chống
        // race StopAsync giữa check IsRunning và gọi — coi như ghi fail, update abort an toàn.
        var app = _app;
        if (app is null)
            return false;
        try
        {
            var queue = app.Services.GetRequiredService<IRequestQueue>();
            await QueueSnapshotStore.SaveAsync(queue.Snapshot(), _snapshotPath);
            return true;
        }
        catch (Exception ex)
        {
            // Coordinator xử lý tiếp được (bỏ qua snapshot) — không được để lỗi ghi file
            // nổ ra ngoài làm đứt chuỗi update; Warn kèm exception để điều tra được nguyên nhân
            _log.Warn($"Không ghi được queue snapshot: {ex.Message}");
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync();
        _gate.Dispose();
        GC.SuppressFinalize(this);
    }
}
