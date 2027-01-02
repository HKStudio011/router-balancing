using System.Net;
using System.Net.Http.Json;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RouterBalancing.Core.Dataset;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Security;
using RouterBalancing.Core.Server;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Storage;
using RouterBalancing.Core.Update;

namespace router_balancing_test.Server;

public class ProxyHostTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly AppSettingsService _settings;
    private readonly LogService _log;
    private readonly ClientKeyService _clientKeys;
    private readonly HttpClient _client = new();
    private readonly string _snapshotDirectory = Path.Combine(Path.GetTempPath(), "rb-proxyhost-" + Guid.NewGuid().ToString("N"));
    private string SnapshotPath => Path.Combine(_snapshotDirectory, "queue-snapshot.json");

    public ProxyHostTests()
    {
        // TestDb chỉ tạo file trống — phải migrate schema trước khi service đọc AppSettings
        DbInitializer.Initialize(_db.CreateFactory());
        var factory = _db.CreateFactory();
        _settings = new AppSettingsService(factory);
        _log = new LogService(factory);
        _clientKeys = new ClientKeyService(_db.CreateFactory());
        // Port 0-style: lấy port trống để test không đụng port thật của app đang chạy
        _settings.Set(SettingsKeys.Port, PortSelector.FindAvailable(24000));
        Directory.CreateDirectory(_snapshotDirectory);
    }

    public void Dispose()
    {
        _client.Dispose();
        _log.Dispose();
        _settings.Dispose();
        _db.Dispose();
        if (Directory.Exists(_snapshotDirectory)) Directory.Delete(_snapshotDirectory, recursive: true);
    }

    private async Task<ProxyHost> StartHostAsync()
    {
        var feed = new TraceFeed(_log);
        var host = new ProxyHost(_settings, _log, _db.CreateFactory(), new DpapiSecretProtector(), _clientKeys,
            new DirectProxyPool(), feed, new ApiMonitorStore(feed, _log, TimeProvider.System),
            new DatasetSink(_settings, _log, TimeProvider.System), new NullJournalWriter(), new DrainGate(), new ProviderQuotaGate(TimeProvider.System), SnapshotPath);
        await host.StartAsync();
        _client.BaseAddress = new Uri($"http://127.0.0.1:{host.Port}");
        return host;
    }

    [Fact]
    public async Task StartAsync_WhenPortFree_RunsOnPreferredPort()
    {
        await using var host = await StartHostAsync();

        Assert.True(host.IsRunning);
        Assert.Equal(_settings.Port, host.Port);
        var response = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task StartAsync_WhenPreferredPortBusy_FallsBackToAvailablePort()
    {
        // Chiếm port ưa thích rồi host phải tự chọn port khác
        var busyPort = _settings.Port;
        using var blocker = new System.Net.Sockets.TcpListener(IPAddress.Loopback, busyPort);
        blocker.Start();

        await using var host = await StartHostAsync();

        Assert.NotEqual(busyPort, host.Port);
        var response = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task StartAsync_WhenLanAccessEnabled_RespondsOnNonLoopbackAddress()
    {
        _settings.Set(SettingsKeys.LanAccess, true);

        await using var host = await StartHostAsync();

        var lanUrls = LanUrlProvider.GetUrls(host.Port!.Value);
        Assert.NotEmpty(lanUrls); // máy dev luôn có ≥1 NIC non-loopback (vEthernet/ Wi-Fi/ LAN)
        using var lanClient = new HttpClient { BaseAddress = new Uri(lanUrls[0]) };
        var response = await lanClient.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Health_WhenApiKeyEnabled_StillOpen()
    {
        await _clientKeys.CreateAsync(new ClientKeyDraft("health", null, null));
        await using var _ = await StartHostAsync();

        var response = await _client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Models_WhenApiKeyEnabled_RequiresKey()
    {
        var (_, plaintext) = await _clientKeys.CreateAsync(new ClientKeyDraft("models", null, null));
        await using var _ = await StartHostAsync();

        var withoutKey = await _client.GetAsync("/v1/models");
        using var withKey = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
        withKey.Headers.Authorization = new("Bearer", plaintext);
        var withKeyResponse = await _client.SendAsync(withKey);

        Assert.Equal(HttpStatusCode.Unauthorized, withoutKey.StatusCode);
        Assert.Equal(HttpStatusCode.OK, withKeyResponse.StatusCode);
    }

    [Fact]
    public async Task Models_ReturnsOpenAiListShape_WithEnabledModels()
    {
        using (var db = _db.CreateFactory().CreateDbContext())
        {
            var provider = new Provider { Name = "OpenAI", BaseUrl = "https://api.openai.com" };
            provider.Models.Add(new Model { ModelId = "gpt-4o-mini", Enabled = true });
            provider.Models.Add(new Model { ModelId = "gpt-4o", Enabled = false });
            db.Providers.Add(provider);
            db.SaveChanges();
        }
        await using var host = await StartHostAsync();

        var response = await _client.GetFromJsonAsync<JsonElement>("/v1/models");

        Assert.Equal("list", response.GetProperty("object").GetString());
        var data = response.GetProperty("data").EnumerateArray().ToList();
        Assert.Single(data);
        Assert.Equal("gpt-4o-mini", data[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task StopAsync_ThenRequest_Fails()
    {
        var host = await StartHostAsync();

        await host.StopAsync();

        Assert.False(host.IsRunning);
        await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAsync("/health"));
        await host.DisposeAsync();
    }

    [Fact]
    public async Task RestartAsync_PicksUpNewPortSetting()
    {
        var host = await StartHostAsync();
        var oldPort = host.Port;
        _settings.Set(SettingsKeys.Port, PortSelector.FindAvailable(25000));

        await host.RestartAsync();

        Assert.True(host.IsRunning);
        Assert.NotEqual(oldPort, host.Port);
        _client.BaseAddress = new Uri($"http://127.0.0.1:{host.Port}");
        var response = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await host.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_WhenStarted_RaisesStateChanged()
    {
        var feed = new TraceFeed(_log);
        var host = new ProxyHost(_settings, _log, _db.CreateFactory(), new DpapiSecretProtector(), _clientKeys,
            new DirectProxyPool(), feed, new ApiMonitorStore(feed, _log, TimeProvider.System),
            new DatasetSink(_settings, _log, TimeProvider.System), new NullJournalWriter(), new DrainGate(), new ProviderQuotaGate(TimeProvider.System), SnapshotPath);
        var raised = 0;
        host.StateChanged += () => raised++;

        await host.StartAsync();
        await host.StartAsync(); // no-op — không được phát event lần hai

        Assert.Equal(1, raised);
        await host.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_WhenCalledTwice_IsIdempotent()
    {
        var feed = new TraceFeed(_log);
        var host = new ProxyHost(_settings, _log, _db.CreateFactory(), new DpapiSecretProtector(), _clientKeys,
            new DirectProxyPool(), feed, new ApiMonitorStore(feed, _log, TimeProvider.System),
            new DatasetSink(_settings, _log, TimeProvider.System), new NullJournalWriter(), new DrainGate(), new ProviderQuotaGate(TimeProvider.System), SnapshotPath);
        var raised = 0;
        host.StateChanged += () => raised++;

        await host.StartAsync();
        var port = host.Port;
        await host.StartAsync();

        Assert.True(host.IsRunning);
        Assert.Equal(port, host.Port);
        Assert.Equal(1, raised);
        _client.BaseAddress = new Uri($"http://127.0.0.1:{host.Port}");
        var response = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await host.DisposeAsync();
    }

    [Fact]
    public async Task StopAsync_WhenCalledTwice_IsIdempotent()
    {
        var host = await StartHostAsync();
        var raised = 0;
        host.StateChanged += () => raised++;

        await host.StopAsync();
        Assert.Equal(1, raised);

        await host.StopAsync();

        Assert.False(host.IsRunning);
        Assert.Null(host.Port);
        Assert.Equal(1, raised);
        await host.DisposeAsync();
    }

    [Fact]
    public async Task CancelRequest_WhenNotStarted_ReturnsNotRunning()
    {
        // KHÔNG StartAsync — _app null: bridge phải trả NotRunning mà không chạm container DI (spec §5.1)
        var feed = new TraceFeed(_log);
        await using var host = new ProxyHost(_settings, _log, _db.CreateFactory(), new DpapiSecretProtector(), _clientKeys,
            new DirectProxyPool(), feed, new ApiMonitorStore(feed, _log, TimeProvider.System),
            new DatasetSink(_settings, _log, TimeProvider.System), new NullJournalWriter(), new DrainGate(), new ProviderQuotaGate(TimeProvider.System), SnapshotPath);

        Assert.Equal(RequestCancelResult.NotRunning, host.CancelRequest("any"));
    }

    [Fact]
    public async Task CancelRequest_WhenRunning_DelegatesToCancelService()
    {
        await using var host = await StartHostAsync();

        // id lạ → RequestCancelService trả NotFound; chứng minh bridge resolve đúng
        // IRequestCancelService trong container DI của proxy (không tự xử lý ở host)
        Assert.Equal(RequestCancelResult.NotFound, host.CancelRequest("missing-id"));
    }

    [Fact]
    public async Task GetTotalInFlight_ReturnsZero_WhenNotRunning()
    {
        // KHÔNG StartAsync — _app null: bridge phải trả 0 mà không chạm container DI
        var feed = new TraceFeed(_log);
        await using var host = new ProxyHost(_settings, _log, _db.CreateFactory(), new DpapiSecretProtector(), _clientKeys,
            new DirectProxyPool(), feed, new ApiMonitorStore(feed, _log, TimeProvider.System),
            new DatasetSink(_settings, _log, TimeProvider.System), new NullJournalWriter(), new DrainGate(), new ProviderQuotaGate(TimeProvider.System), SnapshotPath);

        Assert.Equal(0, host.GetTotalInFlight());
    }

    [Fact]
    public async Task GetTotalPendingWork_ReturnsSameAsInFlight_WhenNotRunning()
    {
        // Legacy host không có khái niệm unsettled response — pending work == in-flight
        // (cả hai đều 0 khi host chưa chạy, không chạm container DI)
        var feed = new TraceFeed(_log);
        await using var host = new ProxyHost(_settings, _log, _db.CreateFactory(), new DpapiSecretProtector(), _clientKeys,
            new DirectProxyPool(), feed, new ApiMonitorStore(feed, _log, TimeProvider.System),
            new DatasetSink(_settings, _log, TimeProvider.System), new NullJournalWriter(), new DrainGate(), new ProviderQuotaGate(TimeProvider.System), SnapshotPath);

        Assert.Equal(host.GetTotalInFlight(), host.GetTotalPendingWork());
    }

    [Fact]
    public async Task TryWriteQueueSnapshotAsync_ReturnsFalse_WhenNotRunning()
    {
        // KHÔNG StartAsync — _app null: không có queue để snapshot, phải false chứ không throw
        var feed = new TraceFeed(_log);
        await using var host = new ProxyHost(_settings, _log, _db.CreateFactory(), new DpapiSecretProtector(), _clientKeys,
            new DirectProxyPool(), feed, new ApiMonitorStore(feed, _log, TimeProvider.System),
            new DatasetSink(_settings, _log, TimeProvider.System), new NullJournalWriter(), new DrainGate(), new ProviderQuotaGate(TimeProvider.System), SnapshotPath);

        Assert.False(await host.TryWriteQueueSnapshotAsync());
    }

    [Fact]
    public async Task GetTotalInFlight_WhenRunning_ReturnsZero()
    {
        // Host chạy nhưng chưa có request nào đang phục vụ — đồng thời chứng minh
        // bridge resolve được IExecutionList từ container DI của proxy
        await using var host = await StartHostAsync();

        Assert.Equal(0, host.GetTotalInFlight());
    }

    [Fact]
    public async Task TryWriteQueueSnapshotAsync_WhenRunning_WritesLoadableSnapshot()
    {
        await using var host = await StartHostAsync();

        var written = await host.TryWriteQueueSnapshotAsync();

        Assert.True(written);
        Assert.True(File.Exists(SnapshotPath));
        var snapshot = await QueueSnapshotStore.LoadAsync(SnapshotPath);
        Assert.NotNull(snapshot);
        Assert.Equal(QueueSnapshotStore.CurrentVersion, snapshot!.Version);
        Assert.Empty(snapshot.Requests);
    }

    [Fact]
    public async Task QueuedSnapshot_RacingStop_DoesNotUseDisposedServiceProvider()
    {
        var feed = new TraceFeed(_log);
        var queue = new BlockingQueue();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<IRequestQueue>(_ => queue);
        var app = builder.Build();
        await using var host = new ProxyHost(_settings, _log, _db.CreateFactory(), new DpapiSecretProtector(), _clientKeys,
            new DirectProxyPool(), feed, new ApiMonitorStore(feed, _log, TimeProvider.System),
            new DatasetSink(_settings, _log, TimeProvider.System), new NullJournalWriter(), new DrainGate(),
            new ProviderQuotaGate(TimeProvider.System), SnapshotPath);
        typeof(ProxyHost).GetField("_app", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(host, app);
        var readTask = Task.Run(() => host.QueuedSnapshot());
        await queue.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopTask = host.StopAsync();
        _ = await Task.WhenAny(queue.DisposeEntered.Task, Task.Delay(TimeSpan.FromMilliseconds(250)));
        queue.AllowReturn.Set();

        await Task.WhenAll(readTask, stopTask).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(await readTask);
        Assert.False(queue.DisposedAtReturn);
        Assert.True(queue.Disposed);
    }

    private sealed class BlockingQueue : IRequestQueue, IDisposable
    {
        private bool _disposed;
        public bool Disposed => _disposed;
        public bool DisposedAtReturn { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DisposeEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim AllowReturn { get; } = new(false);
        public event Action? Changed { add { } remove { } }
        public bool Enqueue(ProxyRequest request) => true;
        public bool Peek([NotNullWhen(true)] out ProxyRequest? request) { request = null; return false; }
        public bool Take(string id, [NotNullWhen(true)] out ProxyRequest? request) { request = null; return false; }
        public bool TryRemove(string id, [NotNullWhen(true)] out ProxyRequest? request) { request = null; return false; }
        public bool TryRemoveBatch(IReadOnlyList<string> ids, out IReadOnlyList<ProxyRequest> removed) { removed = []; return true; }
        public bool SetPriority(string id, RequestPriority priority) => true;
        public bool Contains(string id) => false;

        public IReadOnlyList<ProxyRequest> Snapshot()
        {
            Entered.TrySetResult();
            AllowReturn.Wait(TimeSpan.FromSeconds(5));
            if (_disposed) throw new ObjectDisposedException(nameof(BlockingQueue));
            DisposedAtReturn = _disposed;
            return [];
        }

        public void Dispose()
        {
            _disposed = true;
            DisposeEntered.TrySetResult();
        }
    }

    [Fact]
    public async Task StopAsync_PurgesTraceFeed()
    {
        var feed = new TraceFeed(_log);
        var host = new ProxyHost(_settings, _log, _db.CreateFactory(), new DpapiSecretProtector(), _clientKeys,
            new DirectProxyPool(), feed, new ApiMonitorStore(feed, _log, TimeProvider.System),
            new DatasetSink(_settings, _log, TimeProvider.System), new NullJournalWriter(), new DrainGate(), new ProviderQuotaGate(TimeProvider.System), SnapshotPath);
        feed.Publish(new TraceEvent("id1", TraceStage.Received, "m1", null, null, null, null, null,
            DateTimeOffset.Now));
        Assert.Single(feed.Snapshot());

        await host.StartAsync();
        await host.StopAsync();

        Assert.Empty(feed.Snapshot());
        Assert.Empty(feed.ActiveSnapshot());
        await host.DisposeAsync();
    }
}
