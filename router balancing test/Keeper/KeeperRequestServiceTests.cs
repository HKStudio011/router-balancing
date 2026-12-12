using System.Net;
using System.Text;
using System.Threading.Channels;
using Google.Protobuf;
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
using RouterBalancing.Keeper.Requests;
using RouterBalancing.Keeper.Generations;
using KeeperRequestService = RouterBalancing.Keeper.Requests.KeeperRequestService;

namespace router_balancing_test.Keeper;

/// <summary>Kiểm tra Execute thật qua queue/engine và response frames.</summary>
public sealed class KeeperRequestServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly AppSettingsService _settings;
    private readonly LogService _log;
    private readonly ClientKeyService _clientKeys;
    private readonly DpapiSecretProtector _protector = new();
    private WebApplication? _app;

    public KeeperRequestServiceTests()
    {
        DbInitializer.Initialize(_db.CreateFactory());
        var factory = _db.CreateFactory();
        _settings = new AppSettingsService(factory);
        _log = new LogService(factory);
        _clientKeys = new ClientKeyService(factory);
    }

    [Fact]
    public async Task Execute_StreamingRequest_AcceptsBeforeContentAndSkipsInternalKeepAlive()
    {
        var upstream = new GatedUpstream();
        var service = await StartAsync(upstream);
        var writer = new FrameWriter();
        var execute = service.ExecuteAsync(Envelope("stream-request", stream: true), writer, CancellationToken.None);

        var accepted = await writer.NextAsync();
        Assert.Equal(ResponseFrame.PayloadOneofCase.Accepted, accepted.PayloadCase);
        Assert.True(accepted.Accepted.IsStream);
        Assert.Equal("stream-request", accepted.RequestId);
        Assert.Equal(0UL, accepted.Sequence);

        await upstream.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, upstream.Calls);
        Assert.DoesNotContain(writer.Frames, frame => frame.PayloadCase == ResponseFrame.PayloadOneofCase.BodyChunk);
        upstream.Release();
        await execute.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.DoesNotContain(writer.Frames, frame => frame.PayloadCase == ResponseFrame.PayloadOneofCase.BodyChunk
            && frame.BodyChunk.Data.ToStringUtf8().Contains("keep-alive"));
        Assert.Contains(writer.Frames, frame => frame.PayloadCase == ResponseFrame.PayloadOneofCase.BodyChunk);
        Assert.Equal(TerminalKind.Completed, writer.Frames[^1].Terminal.Kind);
        Assert.Equal(writer.Frames.Select(frame => frame.Sequence).ToArray(),
            writer.Frames.Select(frame => frame.Sequence).Order().ToArray());
    }

    [Fact]
    public async Task Execute_InvalidRequest_DoesNotAcceptOrReturnFakeSuccess()
    {
        var service = await StartAsync(new GatedUpstream());
        var writer = new FrameWriter();

        await service.ExecuteAsync(Envelope("invalid-request", stream: false, body: "not-json"), writer,
            CancellationToken.None);

        Assert.DoesNotContain(writer.Frames, frame => frame.PayloadCase == ResponseFrame.PayloadOneofCase.Accepted);
        var started = Assert.Single(writer.Frames, frame => frame.PayloadCase == ResponseFrame.PayloadOneofCase.ResponseStarted);
        Assert.Equal(400, started.ResponseStarted.Status);
        Assert.Equal(TerminalKind.Failed, writer.Frames[^1].Terminal.Kind);
    }

    private async Task<KeeperRequestService> StartAsync(IUpstreamClient upstream)
    {
        using var db = _db.CreateFactory().CreateDbContext();
        db.Providers.Add(new Provider
        {
            Name = "keeper-provider",
            BaseUrl = "https://api.openai.com",
            Type = ProviderType.OpenAI,
            MaxConcurrent = 1,
            Models = { new Model { ModelId = "m1", Enabled = true } },
            Accounts = { new ProviderAccount { Name = "a1", Enabled = true, ApiKeyEncrypted = _protector.Protect("sk-live") } },
        });
        db.SaveChanges();

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IAppSettingsService>(_settings);
        builder.Services.AddSingleton<ILogService>(_log);
        builder.Services.AddSingleton<IDbContextFactory<RouterBalancingDbContext>>(_db.CreateFactory());
        builder.Services.AddSingleton<IClientKeyService>(_clientKeys);
        ProxyApp.ConfigureServices(builder, _protector, new DirectProxyPool());
        builder.Services.AddSingleton<ResponseFinalizationTracker>();
        builder.Services.AddSingleton<KeeperPendingRequestRegistry>();
        builder.Services.AddSingleton(sp =>
        {
            var lifecycle = new KeeperLifecycle(
                sp.GetRequiredService<IRequestQueue>(), sp.GetRequiredService<IExecutionList>(),
                sp.GetRequiredService<ResponseFinalizationTracker>(),
                new KeeperDispatchGate(sp.GetRequiredService<DrainGate>()));
            lifecycle.Activate();
            return lifecycle;
        });
        builder.Services.AddSingleton(upstream);
        builder.Services.AddSingleton<KeeperRequestService>();
        _app = builder.Build();
        await _app.StartAsync();
        return _app.Services.GetRequiredService<KeeperRequestService>();
    }

    private static RequestEnvelope Envelope(string id, bool stream, string? body = null) => new()
    {
        ProtocolMajor = 1,
        RequestId = id,
        GenerationId = Guid.NewGuid().ToString(),
        InternalAttempt = 1,
        Endpoint = RouterBalancing.Contracts.Keeper.V1.ProxyEndpoint.Chat,
        Priority = RouterBalancing.Contracts.Keeper.V1.RequestPriority.Normal,
        AdmissionOrder = 1,
        Body = ByteString.CopyFromUtf8(body ?? $"{{\"model\":\"m1\",\"messages\":[{{\"role\":\"user\"}}],\"stream\":{stream.ToString().ToLowerInvariant()}}}"),
    };

    public void Dispose()
    {
        _app?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _log.Dispose();
        _settings.Dispose();
        _db.Dispose();
    }
}

internal sealed class GatedUpstream : IUpstreamClient
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SharedUpstreamObservation? _observation;
    private readonly string _generation;
    private readonly bool _validChatResponse;
    internal int Calls;
    internal Task Entered => _entered.Task;
    internal Task Cancelled => _cancelled.Task;
    internal void Release() => _release.TrySetResult();

    internal GatedUpstream(SharedUpstreamObservation? observation = null, string generation = "",
        bool validChatResponse = false)
    {
        _observation = observation;
        _generation = generation;
        _validChatResponse = validChatResponse;
    }

    public async Task<HttpResponseMessage> PostAsync(Provider provider, string apiKey, string path,
        byte[] body, string idempotencyKey, CancellationToken ct)
    {
        System.Threading.Interlocked.Increment(ref Calls);
        _observation?.Enter(_generation, idempotencyKey, Encoding.UTF8.GetString(body));
        _entered.TrySetResult();
        try
        {
            await _release.Task.WaitAsync(ct);
            var payload = _validChatResponse
                ? "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\n" +
                  "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                  "data: [DONE]\n\n"
                : "data: {\"x\":1}\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "text/event-stream"),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _cancelled.TrySetResult();
            throw;
        }
        finally
        {
            _observation?.Exit();
        }
    }
}

internal sealed class SharedUpstreamObservation
{
    private readonly object _sync = new();
    private readonly List<Entry> _entries = [];
    private int _active;

    internal int MaxActive { get; private set; }
    internal IReadOnlyList<Entry> Entries { get { lock (_sync) return _entries.ToList(); } }

    internal void Enter(string generation, string requestId, string body)
    {
        lock (_sync)
        {
            _active++;
            MaxActive = Math.Max(MaxActive, _active);
            _entries.Add(new Entry(generation, requestId, body));
        }
    }

    internal void Exit()
    {
        lock (_sync) _active--;
    }

    internal sealed record Entry(string Generation, string RequestId, string Body);
}

internal sealed class FrameWriter : IServerStreamWriter<ResponseFrame>
{
    public WriteOptions? WriteOptions { get; set; }

    private readonly Channel<ResponseFrame> _channel = Channel.CreateUnbounded<ResponseFrame>();
    private readonly List<ResponseFrame> _frames = [];
    internal IReadOnlyList<ResponseFrame> Frames
    {
        get { lock (_frames) return _frames.ToList(); }
    }

    public Task WriteAsync(ResponseFrame message)
    {
        lock (_frames) _frames.Add(message);
        if (!_channel.Writer.TryWrite(message)) throw new InvalidOperationException("Frame channel closed");
        return Task.CompletedTask;
    }

    internal async Task<ResponseFrame> NextAsync()
    {
        await _channel.Reader.WaitToReadAsync();
        return await _channel.Reader.ReadAsync();
    }
}
