using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RouterBalancing.Core.Domain;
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

    internal HandoffProcessFixture(GatedUpstream oldUpstream, GatedUpstream newUpstream,
        int holdingRequestLimit = HoldingCapacityLimiter.MaxRequests)
    {
        OldUpstream = oldUpstream;
        NewUpstream = newUpstream;
        DbInitializer.Initialize(_db.CreateFactory());
        var factory = _db.CreateFactory();
        _settings = new AppSettingsService(factory);
        _log = new LogService(factory);
        _clientKeys = new ClientKeyService(factory);
        Registry = new GenerationClientRegistry(holdingRequestLimit: holdingRequestLimit);
        Coordinator = new GenerationHandoffCoordinator(Registry);
    }

    internal GatedUpstream OldUpstream { get; }
    internal GatedUpstream NewUpstream { get; }
    internal GenerationClientRegistry Registry { get; }
    internal GenerationHandoffCoordinator Coordinator { get; }
    internal Guid OldGenerationId { get; } = Guid.NewGuid();
    internal Guid NewGenerationId { get; } = Guid.NewGuid();
    internal string OldPipe { get; } = Guid.NewGuid().ToString("N");
    internal string NewPipe { get; } = Guid.NewGuid().ToString("N");
    internal Dictionary<string, KeeperEventBus> EventBuses { get; } = [];
    internal HttpClient Client { get; private set; } = null!;
    internal HttpClient StreamClient { get; private set; } = null!;

    internal async Task StartAsync()
    {
        using (var db = _db.CreateFactory().CreateDbContext())
        {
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
            db.SaveChanges();
        }

        _apps.Add(await StartKeeperAsync(OldPipe, OldUpstream));
        await Registry.RegisterAsync(OldGenerationId, OldPipe);
        _apps.Add(await StartKeeperAsync(NewPipe, NewUpstream));
        await Coordinator.PrepareAsync(OldGenerationId, NewGenerationId, NewPipe);

        var ownerBuilder = WebApplication.CreateSlimBuilder();
        ownerBuilder.WebHost.ConfigureKestrel(options => options.ListenLocalhost(FreePort(),
            listen => listen.Protocols = HttpProtocols.Http1AndHttp2));
        ownerBuilder.Logging.ClearProviders();
        var owner = ownerBuilder.Build();
        PublicRequestEndpoints.Map(owner, Registry);
        await owner.StartAsync();
        _apps.Add(owner);
        Client = new HttpClient { BaseAddress = new Uri(owner.Urls.First()) };
        StreamClient = new HttpClient(new HttpClientHandler { MaxConnectionsPerServer = 1 })
        {
            BaseAddress = new Uri(owner.Urls.First()),
        };
    }

    private async Task<WebApplication> StartKeeperAsync(string pipe, IUpstreamClient upstream)
    {
        var builder = WebApplication.CreateSlimBuilder();
        KeeperGrpcHost.ConfigureBuilder(builder, pipe);
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IAppSettingsService>(_settings);
        builder.Services.AddSingleton<ILogService>(_log);
        builder.Services.AddSingleton<IDbContextFactory<RouterBalancingDbContext>>(_db.CreateFactory());
        builder.Services.AddSingleton<IClientKeyService>(_clientKeys);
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
    }
}
