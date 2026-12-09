using System.Text;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Security;
using RouterBalancing.Core.Server;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Storage;
using RouterBalancing.Keeper.Generations;
using RouterBalancing.Keeper.Requests;
using RouterBalancing.Keeper.Hosting;
using KeeperRequestService = RouterBalancing.Keeper.Requests.KeeperRequestService;
using KeeperControlService = RouterBalancing.Keeper.Generations.KeeperControlService;
using RouterBalancing.SocketOwner.ControlPlane;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.Requests;
using router_balancing.Services;
using router_balancing_test.Keeper;
using CoreEngine = RouterBalancing.Core.Engine;

namespace router_balancing_test.SocketOwner;

/// <summary>Kiểm tra MAUI IProxyHost adapter qua Owner control plane.</summary>
public sealed class SocketOwnerProxyHostTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly AppSettingsService _settings;
    private readonly LogService _log;
    private readonly ClientKeyService _clientKeys;
    private readonly DpapiSecretProtector _protector = new();
    private WebApplication? _keeperApp;
    private GenerationClientRegistry? _registry;

    public SocketOwnerProxyHostTests()
    {
        DbInitializer.Initialize(_db.CreateFactory());
        var factory = _db.CreateFactory();
        _settings = new AppSettingsService(factory);
        _log = new LogService(factory);
        _clientKeys = new ClientKeyService(factory);
    }

    [Fact]
    public async Task UiAdapter_ReadsQueueChangesPriorityAndCancels()
    {
        var upstream = new GatedUpstream();
        await StartAsync(upstream);
        var control = new OwnerControlService(_registry!);
        await using var host = new SocketOwnerProxyHost(control, _settings, _ => _registry!.CurrentPipe!);
        await host.StartAsync();

        var first = Execute("first", admissionOrder: 1);
        await upstream.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        var second = Execute("second", admissionOrder: 2);
        Assert.True(await second.ResponseStream.MoveNext());

        Assert.Equal(1, await host.GetTotalInFlightAsync());
        var queued = Assert.Single(await host.QueuedSnapshotAsync());
        Assert.Equal("second", queued.Id);
        Assert.Equal(RequestPriorityResult.Updated,
            await host.SetRequestPriorityAsync("second", CoreEngine.RequestPriority.High));
        Assert.Equal(CoreEngine.RequestPriority.High, (await host.TryGetQueuedAsync("second"))!.Priority);
        Assert.Equal(RequestCancelResult.Cancelled, await host.CancelRequestAsync("second"));
        Assert.Empty(await host.QueuedSnapshotAsync());

        upstream.Release();
        await foreach (var _ in first.ResponseStream.ReadAllAsync()) { }
        await host.StopAsync();
        Assert.False(host.IsRunning);
        Assert.Null(host.Port);
    }

    private async Task StartAsync(IUpstreamClient upstream)
    {
        using var db = _db.CreateFactory().CreateDbContext();
        db.Providers.Add(new Provider
        {
            Name = "ui-owner-provider",
            BaseUrl = "https://api.openai.com",
            Type = ProviderType.OpenAI,
            MaxConcurrent = 1,
            Models = { new Model { ModelId = "m1", Enabled = true } },
            Accounts = { new ProviderAccount { Name = "a1", Enabled = true, ApiKeyEncrypted = _protector.Protect("sk-live") } },
        });
        db.SaveChanges();

        var pipe = Guid.NewGuid().ToString("N");
        var builder = WebApplication.CreateSlimBuilder();
        KeeperGrpcHost.ConfigureBuilder(builder, pipe);
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IAppSettingsService>(_settings);
        builder.Services.AddSingleton<ILogService>(_log);
        builder.Services.AddSingleton<IDbContextFactory<RouterBalancingDbContext>>(_db.CreateFactory());
        builder.Services.AddSingleton<IClientKeyService>(_clientKeys);
        ProxyApp.ConfigureServices(builder, _protector, new DirectProxyPool());
        builder.Services.AddSingleton(upstream);
        builder.Services.AddSingleton<KeeperRequestService>();
        builder.Services.AddSingleton<KeeperControlService>();
        _keeperApp = builder.Build();
        _keeperApp.MapGrpcService<KeeperRequestService>();
        _keeperApp.MapGrpcService<KeeperControlService>();
        await _keeperApp.StartAsync();
        _registry = new GenerationClientRegistry(pipe);
        await _registry.RegisterAsync(Guid.NewGuid(), pipe);
    }

    private AsyncServerStreamingCall<ResponseFrame> Execute(string id, ulong admissionOrder)
    {
        var envelope = new RequestEnvelope
        {
            ProtocolMajor = 1,
            RequestId = id,
            GenerationId = _registry!.Current.Id.ToString(),
            InternalAttempt = 1,
            Endpoint = RouterBalancing.Contracts.Keeper.V1.ProxyEndpoint.Chat,
            Priority = RouterBalancing.Contracts.Keeper.V1.RequestPriority.Normal,
            AdmissionOrder = admissionOrder,
            Body = Google.Protobuf.ByteString.CopyFromUtf8(
                "{\"model\":\"m1\",\"messages\":[{\"role\":\"user\"}],\"stream\":true}"),
        };
        var exchange = new ClientExchange(id, _registry.Current.Id, envelope.Endpoint,
            envelope.Body.ToByteArray(), envelope.Priority, admissionOrder, DateTimeOffset.UtcNow);
        exchange.StartInternalAttempt();
        _registry.Exchanges.Register(exchange);
        return _registry.Current.Requests.Execute(envelope);
    }

    public void Dispose()
    {
        _keeperApp?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _registry?.Dispose();
        _log.Dispose();
        _settings.Dispose();
        _db.Dispose();
    }
}
