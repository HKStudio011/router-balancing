using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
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
using RouterBalancing.Keeper.Requests;
using RouterBalancing.Keeper.Hosting;
using RouterBalancing.Keeper.Generations;
using router_balancing_test.Keeper;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.PublicHttp;

namespace router_balancing_test.SocketOwner;

/// <summary>Kiểm tra public HTTP → Owner → Keeper qua named pipe.</summary>
public sealed class PublicRequestEndpointsTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly AppSettingsService _settings;
    private readonly LogService _log;
    private readonly ClientKeyService _clientKeys;
    private readonly DpapiSecretProtector _protector = new();
    private WebApplication? _keeperApp;
    private WebApplication? _ownerApp;
    private GenerationClientRegistry? _registry;

    public PublicRequestEndpointsTests()
    {
        DbInitializer.Initialize(_db.CreateFactory());
        var factory = _db.CreateFactory();
        _settings = new AppSettingsService(factory);
        _log = new LogService(factory);
        _clientKeys = new ClientKeyService(factory);
    }

    [Fact]
    public async Task ChatStreamingAndNonStreaming_UseSingleKeeperGeneration()
    {
        var upstream = new GatedUpstream();
        upstream.Release();
        await StartAsync(upstream);
        var client = _ownerApp!.GetTestClient();

        var streamResponse = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = ChatBody(stream: true),
        }, HttpCompletionOption.ResponseHeadersRead);
        var streamBody = await streamResponse.Content.ReadAsStringAsync();
        var plainResponse = await client.PostAsync("/v1/chat/completions", ChatBody(stream: false));
        var plainBody = await plainResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, streamResponse.StatusCode);
        Assert.Contains("{\"x\":1}", streamBody);
        Assert.DoesNotContain("keep-alive", streamBody);
        Assert.Equal(HttpStatusCode.OK, plainResponse.StatusCode);
        Assert.Contains("chatcmpl-aggregated", plainBody);
    }

    [Theory]
    [InlineData(" High ", RequestPriority.High)]
    [InlineData("highest", RequestPriority.Highest)]
    [InlineData(" MAX ", RequestPriority.Highest)]
    public async Task ChatPriorityHeader_UsesLegacyParsing(string header, RequestPriority expected)
    {
        var upstream = new GatedUpstream();
        await StartAsync(upstream);
        TraceEvent? received = null;
        var trace = _keeperApp!.Services.GetRequiredService<ITraceFeed>();
        trace.Published += item =>
        {
            if (item.Stage == TraceStage.Received) received = item;
        };
        var client = _ownerApp!.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = ChatBody(stream: false),
        };
        request.Headers.Add("X-Priority", header);
        var responseTask = client.SendAsync(request);
        await upstream.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(received);
        Assert.Equal(expected, received.Priority);
        upstream.Release();
        await responseTask;
    }

    [Fact]
    public async Task CancelQueuedRequest_UsesCurrentContract()
    {
        var upstream = new GatedUpstream();
        await StartAsync(upstream);
        var client = _ownerApp!.GetTestClient();
        var first = client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = ChatBody(stream: true),
        }, HttpCompletionOption.ResponseHeadersRead);
        await upstream.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        var second = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = ChatBody(stream: true),
        }, HttpCompletionOption.ResponseHeadersRead);
        var requestId = second.Headers.GetValues("X-Request-Id").Single();

        var cancel = await client.PostAsync($"/v1/requests/{requestId}/cancel", null);
        var secondBody = await second.Content.ReadAsStringAsync();
        upstream.Release();
        await first;

        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        Assert.Contains("cancelled", await cancel.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Contains("cancelled", secondBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ModelsAndRequestSnapshot_UseLegacyShapes()
    {
        var upstream = new GatedUpstream();
        upstream.Release();
        await StartAsync(upstream);
        var client = _ownerApp!.GetTestClient();

        var models = await client.GetAsync("/v1/models");
        var requests = await client.GetAsync("/v1/requests");

        Assert.Equal(HttpStatusCode.OK, models.StatusCode);
        Assert.Equal(HttpStatusCode.OK, requests.StatusCode);
        Assert.Contains("m1", await models.Content.ReadAsStringAsync());
        Assert.Contains("requests", await requests.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PublicEndpoints_WhenPaused_Return503()
    {
        var upstream = new GatedUpstream();
        upstream.Release();
        await StartAsync(upstream);
        var client = _ownerApp!.GetTestClient();
        _registry!.PauseIngress();

        var models = await client.GetAsync("/v1/models");
        var requests = await client.GetAsync("/v1/requests");
        var chat = await client.PostAsync("/v1/chat/completions", ChatBody(stream: false));
        var cancel = await client.PostAsync("/v1/requests/missing/cancel", null);
        var priority = await client.PostAsync("/v1/requests/missing/priority",
            new StringContent("{\"priority\":\"high\"}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, models.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, requests.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, chat.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, cancel.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, priority.StatusCode);
    }

    [Fact]
    public async Task Models_WhenHoldingCapacityExhausted_Returns503()
    {
        var upstream = new GatedUpstream();
        upstream.Release();
        await StartAsync(upstream, holdingRequestLimit: 1);
        var client = _ownerApp!.GetTestClient();
        _registry!.SetIngress(_registry.Ingress.Id, holding: true);
        using var admission = _registry.Admit(0);

        var response = await client.GetAsync("/v1/models");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Models_WhenClientKeyEnabledWithoutCredential_Returns401()
    {
        await _clientKeys.CreateAsync(new ClientKeyDraft("owner-models", null, null));
        var upstream = new GatedUpstream();
        upstream.Release();
        await StartAsync(upstream);
        var client = _ownerApp!.GetTestClient();

        var response = await client.GetAsync("/v1/models");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("invalid_api_key", await response.Content.ReadAsStringAsync());
    }

    private async Task StartAsync(IUpstreamClient upstream, int? holdingRequestLimit = null)
    {
        using var db = _db.CreateFactory().CreateDbContext();
        db.Providers.Add(new Provider
        {
            Name = "owner-provider",
            BaseUrl = "https://api.openai.com",
            Type = ProviderType.OpenAI,
            MaxConcurrent = 1,
            Models = { new Model { ModelId = "m1", Enabled = true } },
            Accounts = { new ProviderAccount { Name = "a1", Enabled = true, ApiKeyEncrypted = _protector.Protect("sk-live") } },
        });
        db.SaveChanges();

        var pipe = Guid.NewGuid().ToString("N");
        var keeperBuilder = WebApplication.CreateSlimBuilder();
        KeeperGrpcHost.ConfigureBuilder(keeperBuilder, pipe);
        keeperBuilder.Logging.ClearProviders();
        keeperBuilder.Services.AddSingleton<IAppSettingsService>(_settings);
        keeperBuilder.Services.AddSingleton<ILogService>(_log);
        keeperBuilder.Services.AddSingleton<IDbContextFactory<RouterBalancingDbContext>>(_db.CreateFactory());
        keeperBuilder.Services.AddSingleton<IClientKeyService>(_clientKeys);
        ProxyApp.ConfigureServices(keeperBuilder, _protector, new DirectProxyPool());
        keeperBuilder.Services.AddSingleton(upstream);
        keeperBuilder.Services.AddSingleton<KeeperRequestService>();
        _keeperApp = keeperBuilder.Build();
        _keeperApp.MapGrpcService<KeeperRequestService>();
        _keeperApp.MapGrpcService<KeeperControlService>();
        await _keeperApp.StartAsync();

        _registry = holdingRequestLimit is null
            ? new GenerationClientRegistry()
            : new GenerationClientRegistry(holdingRequestLimit: holdingRequestLimit.Value);
        await _registry.RegisterAsync(Guid.NewGuid(), pipe);

        var ownerBuilder = WebApplication.CreateSlimBuilder();
        ownerBuilder.WebHost.UseTestServer();
        ownerBuilder.Logging.ClearProviders();
        ownerBuilder.Services.AddSingleton(_registry);
        _ownerApp = ownerBuilder.Build();
        PublicRequestEndpoints.Map(_ownerApp, _registry);
        await _ownerApp.StartAsync();
    }

    private static StringContent ChatBody(bool stream) =>
        new($"{{\"model\":\"m1\",\"messages\":[{{\"role\":\"user\"}}],\"stream\":{stream.ToString().ToLowerInvariant()}}}",
            Encoding.UTF8, "application/json");

    public void Dispose()
    {
        _ownerApp?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _keeperApp?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _registry?.Dispose();
        _log.Dispose();
        _settings.Dispose();
        _db.Dispose();
    }
}
