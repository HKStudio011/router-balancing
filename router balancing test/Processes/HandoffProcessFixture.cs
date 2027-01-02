using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Dataset;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Security;
using RouterBalancing.Core.Server;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Storage;
using RouterBalancing.Keeper.Generations;
using RouterBalancing.Keeper.Hosting;
using RouterBalancing.Keeper.Requests;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.Handoff;
using RouterBalancing.SocketOwner.PublicHttp;
using router_balancing_test.Keeper;

namespace router_balancing_test.Processes;

/// <summary>Hai Keeper processes + public Owner + coordinator cho real handoff tests.</summary>
internal sealed class HandoffProcessFixture : IAsyncDisposable
{
    private readonly TestDb _db = new();
    private readonly AppSettingsService _settings;
    private readonly LogService _log;
    private readonly ClientKeyService _clientKeys;
    private readonly DpapiSecretProtector _protector = new();
    private readonly List<WebApplication> _apps = [];
    private readonly bool _failNewActivationAck;
    private readonly bool _unknownWithdrawal;
    private readonly bool _useHttp2;
    private readonly IDatasetSink? _datasetSink;
    private readonly bool _hangNewKeeperStatus;
    private readonly bool _refuseOldSeal;
    private readonly StatusHangControl _statusHangControl = new();
    private readonly StatusFailureControl _statusFailureControl = new();

    internal HandoffProcessFixture(GatedUpstream oldUpstream, GatedUpstream newUpstream,
        int holdingRequestLimit = HoldingCapacityLimiter.MaxRequests,
        bool failNewActivationAck = false, bool useHttp2 = false, bool unknownWithdrawal = false,
        TimeSpan? barrierTimeout = null, IDatasetSink? datasetSink = null,
        bool hangNewKeeperStatus = false, bool refuseOldSeal = false,
        bool failOldKeeperStatus = false)
    {
        _failNewActivationAck = failNewActivationAck;
        _unknownWithdrawal = unknownWithdrawal;
        _useHttp2 = useHttp2;
        _datasetSink = datasetSink;
        _hangNewKeeperStatus = hangNewKeeperStatus;
        _refuseOldSeal = refuseOldSeal;
        _statusHangControl.Hang = hangNewKeeperStatus;
        _statusFailureControl.Fail = failOldKeeperStatus;
        OldUpstream = oldUpstream;
        NewUpstream = newUpstream;
        DbInitializer.Initialize(_db.CreateFactory());
        var factory = _db.CreateFactory();
        _settings = new AppSettingsService(factory);
        _log = new LogService(factory);
        _clientKeys = new ClientKeyService(factory);
        Registry = new GenerationClientRegistry(holdingRequestLimit: holdingRequestLimit);
        HandoffJournalPath = _db.DbPath + ".handoff.json";
        Coordinator = new GenerationHandoffCoordinator(Registry, new HandoffJournal(HandoffJournalPath),
            barrierTimeout);
    }

    internal AppSettingsService Settings => _settings;
    internal LogService Log => _log;
    internal GatedUpstream OldUpstream { get; }
    internal GatedUpstream NewUpstream { get; }
    internal GenerationClientRegistry Registry { get; }
    internal GenerationHandoffCoordinator Coordinator { get; }

    /// <summary>Bật/treo GetStatus của new Keeper — test deadline + status cache của observability.</summary>
    internal bool HangNewKeeperStatus
    {
        get => _statusHangControl.Hang;
        set => _statusHangControl.Hang = value;
    }

    /// <summary>Bật/tắt lỗi GetStatus của old Keeper — test HandoffStalled + countdown-continues.</summary>
    internal bool FailOldKeeperStatus
    {
        get => _statusFailureControl.Fail;
        set => _statusFailureControl.Fail = value;
    }
    internal string HandoffJournalPath { get; }
    internal Guid OldGenerationId { get; } = Guid.NewGuid();
    internal Guid NewGenerationId { get; } = Guid.NewGuid();
    internal string OldPipe { get; } = Guid.NewGuid().ToString("N");
    internal string NewPipe { get; } = Guid.NewGuid().ToString("N");
    internal Dictionary<string, KeeperEventBus> EventBuses { get; } = [];
    internal WebApplication KeeperApp { get; private set; } = null!;
    internal HttpClient Client { get; private set; } = null!;
    internal HttpClient StreamClient { get; private set; } = null!;

    internal async Task StartAsync()
    {
        await SeedProviderAsync();
        _apps.Add(await StartKeeperAsync(OldPipe, OldUpstream));
        await Registry.RegisterAsync(OldGenerationId, OldPipe);
        _apps.Add(await StartKeeperAsync(NewPipe, NewUpstream));
        await Coordinator.PrepareAsync(OldGenerationId, NewGenerationId, NewPipe);
        await StartPublicOwnerAsync();
    }

    /// <summary>Start chỉ old generation để test package entry point điều phối handoff thật.</summary>
    internal async Task StartOldOnlyAsync()
    {
        await SeedProviderAsync();
        _apps.Add(await StartKeeperAsync(OldPipe, OldUpstream));
        await Registry.RegisterAsync(OldGenerationId, OldPipe);
        await StartPublicOwnerAsync();
    }

    internal string DataDirectory => Path.GetDirectoryName(_db.DbPath)!;

    internal async Task StartAdditionalKeeperAsync(string pipe, IUpstreamClient upstream) =>
        _apps.Add(await StartKeeperAsync(pipe, upstream));

    private async Task SeedProviderAsync()
    {
        using var db = _db.CreateFactory().CreateDbContext();
        db.Providers.Add(new Provider
        {
            Name = "handoff-provider",
            BaseUrl = "https://api.openai.com",
            Type = ProviderType.OpenAI,
            MaxConcurrent = 1,
            Models = { new Model { ModelId = "m1", Enabled = true } },
            Accounts =
            {
                new ProviderAccount
                {
                    Name = "a1",
                    Enabled = true,
                    ApiKeyEncrypted = _protector.Protect("sk-live"),
                },
            },
        });
        await db.SaveChangesAsync();
    }

    private async Task StartPublicOwnerAsync()
    {
        var ownerBuilder = WebApplication.CreateSlimBuilder();
        ownerBuilder.WebHost.ConfigureKestrel(options => options.ListenLocalhost(FreePort(),
            listen => listen.Protocols = _useHttp2 ? HttpProtocols.Http2 : HttpProtocols.Http1AndHttp2));
        ownerBuilder.Logging.ClearProviders();
        var owner = ownerBuilder.Build();
        PublicRequestEndpoints.Map(owner, Registry);
        await owner.StartAsync();
        _apps.Add(owner);
        Client = _useHttp2
            ? new HttpClient(new SocketsHttpHandler { EnableMultipleHttp2Connections = true })
            {
                BaseAddress = new Uri(owner.Urls.First()),
                DefaultRequestVersion = System.Net.HttpVersion.Version20,
                DefaultVersionPolicy = System.Net.Http.HttpVersionPolicy.RequestVersionExact,
            }
            : new HttpClient { BaseAddress = new Uri(owner.Urls.First()) };
        StreamClient = new HttpClient(new HttpClientHandler { MaxConnectionsPerServer = 1 })
        {
            BaseAddress = new Uri(owner.Urls.First()),
        };
    }

    internal async Task<string> CreateClientKeyAsync()
    {
        var (_, plaintext) = await _clientKeys.CreateAsync(new ClientKeyDraft("handoff-test", null, null));
        return plaintext;
    }

    private async Task<WebApplication> StartKeeperAsync(string pipe, IUpstreamClient upstream)
    {
        var builder = WebApplication.CreateSlimBuilder();
        KeeperGrpcHost.ConfigureBuilder(builder, pipe);
        if (_failNewActivationAck && pipe == NewPipe)
        {
            builder.Services.AddSingleton<ActivationAckFailureInterceptor>();
            builder.Services.AddGrpc(options => options.Interceptors.Add<ActivationAckFailureInterceptor>());
        }
        if (_unknownWithdrawal && pipe == NewPipe)
        {
            builder.Services.AddSingleton<UnknownWithdrawalInterceptor>();
            builder.Services.AddGrpc(options => options.Interceptors.Add<UnknownWithdrawalInterceptor>());
        }
        if (pipe == NewPipe)
        {
            // Server tạo interceptor qua ActivatorUtilities với constructor args — control do
            // fixture nắm để test bật/tắt trạng thái treo sau khi đã có status cache.
            builder.Services.AddGrpc(options =>
                options.Interceptors.Add<StatusHangInterceptor>(_statusHangControl));
        }
        if (_refuseOldSeal && pipe == OldPipe)
        {
            builder.Services.AddSingleton<SealRefusalInterceptor>();
            builder.Services.AddGrpc(options => options.Interceptors.Add<SealRefusalInterceptor>());
        }
        if (pipe == OldPipe)
        {
            // Passthrough khi Fail=false; test bật để mô phỏng old Keeper mất phản hồi status.
            builder.Services.AddGrpc(options =>
                options.Interceptors.Add<StatusFailureInterceptor>(_statusFailureControl));
        }
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IAppSettingsService>(_settings);
        builder.Services.AddSingleton<ILogService>(_log);
        builder.Services.AddSingleton<IDbContextFactory<RouterBalancingDbContext>>(_db.CreateFactory());
        builder.Services.AddSingleton<IClientKeyService>(_clientKeys);
        if (_datasetSink is not null) builder.Services.AddSingleton<IDatasetSink>(_datasetSink);
        ProxyApp.ConfigureServices(builder, _protector, new DirectProxyPool());
        builder.Services.AddSingleton(upstream);
        var eventBus = new KeeperEventBus();
        EventBuses[pipe] = eventBus;
        builder.Services.AddSingleton(eventBus);
        builder.Services.AddSingleton<KeeperRequestService>();
        builder.Services.AddSingleton<KeeperControlService>();
        var app = builder.Build();
        app.MapGrpcService<KeeperRequestService>();
        app.MapGrpcService<KeeperControlService>();
        await app.StartAsync();
        _ = app.Services.GetRequiredService<KeeperControlService>();
        KeeperApp = app;
        return app;
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var app in _apps) await app.DisposeAsync();
        Registry.Dispose();
        _log.Dispose();
        _settings.Dispose();
        _db.Dispose();
        if (File.Exists(HandoffJournalPath)) File.Delete(HandoffJournalPath);
    }
}

internal sealed class ActivationAckFailureInterceptor : Interceptor
{
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request,
        ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        var response = await continuation(request, context);
        if (context.Method.EndsWith("/Activate", StringComparison.Ordinal))
            throw new RpcException(new Status(StatusCode.Unavailable, "Simulated activation ack loss."));
        return response;
    }
}

internal sealed class UnknownWithdrawalInterceptor : Interceptor
{
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request,
        ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        var response = await continuation(request, context);
        if (context.Method.EndsWith("/WithdrawPending", StringComparison.Ordinal)
            && response is RouterBalancing.Contracts.Keeper.V1.WithdrawPendingResponse withdrawn)
            withdrawn.Requests.Add(new RouterBalancing.Contracts.Keeper.V1.RequestEnvelope
            {
                RequestId = "unknown-withdrawal",
            });
        return response;
    }
}

/// <summary>Treo mọi GetStatus của Keeper khi <see cref="StatusHangControl.Hang"/> — test deadline observability.</summary>
internal sealed class StatusHangInterceptor(StatusHangControl control) : Interceptor
{
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request,
        ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        if (control.Hang && context.Method.EndsWith("/GetStatus", StringComparison.Ordinal))
            // Treo tới khi client/context biến mất (fixture dispose) — không hoàn thành trả lời.
            await Task.Delay(Timeout.Infinite, context.CancellationToken);
        return await continuation(request, context);
    }
}

/// <summary>Trạng thái treo GetStatus do fixture nắm; interceptor do server tạo nhận qua constructor arg.</summary>
internal sealed class StatusHangControl
{
    private int _hang;

    internal bool Hang
    {
        get => Volatile.Read(ref _hang) != 0;
        set => Volatile.Write(ref _hang, value ? 1 : 0);
    }
}

/// <summary>Từ chối GetStatus bằng RpcException khi <see cref="StatusFailureControl.Fail"/> — test HandoffStalled.</summary>
internal sealed class StatusFailureInterceptor(StatusFailureControl control) : Interceptor
{
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request,
        ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        if (control.Fail && context.Method.EndsWith("/GetStatus", StringComparison.Ordinal))
            throw new RpcException(new Status(StatusCode.Unavailable, "Simulated keeper status failure."));
        return await continuation(request, context);
    }
}

/// <summary>Trạng thái lỗi GetStatus do fixture nắm; bật/tắt được để test watchdog stalled.</summary>
internal sealed class StatusFailureControl
{
    private int _fail;

    internal bool Fail
    {
        get => Volatile.Read(ref _fail) != 0;
        set => Volatile.Write(ref _fail, value ? 1 : 0);
    }
}

/// <summary>
/// Từ chối TrySeal ngay cả khi đã quiescent — mô phỏng residue (unsettled/submissions) giữ seal
/// mở sau drain để test post-drain countdown mà không cần tạo residue thật.
/// </summary>
internal sealed class SealRefusalInterceptor : Interceptor
{
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request,
        ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        if (context.Method.EndsWith("/TrySeal", StringComparison.Ordinal)
            && typeof(TResponse) == typeof(RouterBalancing.Contracts.Keeper.V1.SealResponse))
            return (TResponse)(object)new RouterBalancing.Contracts.Keeper.V1.SealResponse
            {
                Sealed = false,
                Certificate = new RouterBalancing.Contracts.Keeper.V1.DrainCertificate(),
                CurrentStatus = new RouterBalancing.Contracts.Keeper.V1.GenerationStatus
                {
                    State = RouterBalancing.Contracts.Keeper.V1.GenerationStatus.Types.State.DrainingIngress,
                },
            };
        return await continuation(request, context);
    }
}
