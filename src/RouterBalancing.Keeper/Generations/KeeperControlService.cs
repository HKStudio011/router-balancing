using Grpc.Core;
using Microsoft.Extensions.Hosting;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Dataset;
using RouterBalancing.Keeper.Requests;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Proxies;
using RouterBalancing.Core.Server;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Domain;
using KeeperControlGrpc = RouterBalancing.Contracts.Keeper.V1.KeeperControlService;
using ContractsRequestPriority = RouterBalancing.Contracts.Keeper.V1.RequestPriority;
using CoreRequestPriority = RouterBalancing.Core.Engine.RequestPriority;

namespace RouterBalancing.Keeper.Generations;

/// <summary>Control plane cho handshake, queue observability và generation lifecycle.</summary>
public sealed class KeeperControlService : KeeperControlGrpc.KeeperControlServiceBase
{
    private readonly IRequestQueue _queue;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly KeeperLifecycle _lifecycle;
    private readonly KeeperPendingRequestRegistry _pendingRequests;
    private readonly KeeperEventBus _eventBus;
    private readonly IAppSettingsService _settings;
    private readonly IProxyPool _proxyPool;
    private readonly ClientKeyAuthCache _authCache;
    private readonly IProviderQuotaGate _quotaGate;
    private readonly ITraceFeed _trace;
    private readonly ILogService _log;
    private readonly GenerationBootstrap? _bootstrap;
    private readonly IDatasetSink? _datasetSink;
    private ulong _configurationRevision;

    /// <summary>Tạo control service dùng chung lifecycle/tracker của generation.</summary>
    public KeeperControlService(IRequestQueue queue, KeeperLifecycle lifecycle,
        KeeperPendingRequestRegistry pendingRequests, KeeperEventBus eventBus,
        IAppSettingsService settings, IProxyPool proxyPool, ClientKeyAuthCache authCache,
        IProviderQuotaGate quotaGate, ITraceFeed trace, ILogService log,
        IHostApplicationLifetime lifetime, GenerationBootstrap? bootstrap = null,
        IDatasetSink? datasetSink = null, IApiMonitorStore? monitorEvents = null)
    {
        _queue = queue;
        _lifetime = lifetime;
        _pendingRequests = pendingRequests;
        _eventBus = eventBus;
        _settings = settings;
        _proxyPool = proxyPool;
        _authCache = authCache;
        _quotaGate = quotaGate;
        _trace = trace;
        _log = log;
        _bootstrap = bootstrap;
        _datasetSink = datasetSink;
        _trace.Published += OnTraceEvent;
        _log.LogAdded += OnLogEntry;
        if (monitorEvents is not null) monitorEvents.RecordChanged += OnMonitorRecord;
        _lifecycle = lifecycle;
        _lifecycle.StartStandby();
    }

    private void OnMonitorRecord(ApiCallRecord record) =>
        _eventBus.PublishMonitor(Google.Protobuf.ByteString.CopyFrom(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new MonitorSnapshot(string.Empty, 0, DateTimeOffset.UtcNow, record))));

    private void OnTraceEvent(TraceEvent item)
    {
        var payload = Google.Protobuf.ByteString.CopyFrom(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(item));
        _eventBus.Publish("trace", payload);
    }

    private void OnLogEntry(LogEntry item) =>
        _eventBus.Publish("log", Google.Protobuf.ByteString.CopyFrom(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(item)));

    /// <summary>Negotiate protocol và execute capability của single generation.</summary>
    public override Task<HandshakeResponse> Handshake(HandshakeRequest request, ServerCallContext context)
    {
        var compatible = request.ProtocolMajor == 1
            && (_bootstrap is null || (request.GenerationId == _bootstrap.GenerationId.ToString()
                && request.ProcessStartedUtcTicks == _bootstrap.ProcessStartedUtcTicks
                && request.ReleaseId == _bootstrap.ReleaseId));
        if (compatible) _lifecycle.ConfigureIdentity(request.GenerationId);
        return Task.FromResult(new HandshakeResponse
        {
            Compatible = compatible,
            ProtocolMajor = 1,
            ProtocolMinor = 0,
            Capabilities = { "execute", "hold", "seal", "activate", "withdraw" },
            RejectionReason = compatible ? string.Empty : "Unsupported protocol major.",
        });
    }

    /// <summary>Đưa new generation vào Holding, nhận request nhưng chưa dispatch.</summary>
    public override Task<GenerationStatus> OpenIngress(HandoffCommand request, ServerCallContext context) =>
        _lifecycle.OpenIngress(request);

    /// <summary>Đóng ingress old nhưng tiếp tục drain queue.</summary>
    public override Task<GenerationStatus> CloseIngress(HandoffCommand request, ServerCallContext context) =>
        _lifecycle.CloseIngress(request);

    /// <summary>Seal old tại quiescent point.</summary>
    public override Task<SealResponse> TrySeal(HandoffCommand request, ServerCallContext context) =>
        _lifecycle.TrySeal(request);

    /// <summary>Mở dispatch cho new generation sau drain certificate.</summary>
    public override Task<GenerationStatus> Activate(ActivateRequest request, ServerCallContext context)
    {
        return _lifecycle.Activate(request);
    }

    /// <summary>Rút Pending chưa dispatch sau khi đã fence new Holding.</summary>
    public override Task<WithdrawPendingResponse> WithdrawPending(HandoffCommand request,
        ServerCallContext context) =>
        // Truyền trace để lifecycle phát event Canceled nguồn System tại điểm rút (spec 005 D3)
        _lifecycle.WithdrawPending(request, _pendingRequests, context.CancellationToken, _trace);

    /// <summary>Drain/close Dataset writer trước khi Owner activate generation mới.</summary>
    public override async Task<Acknowledgement> DrainDataset(HandoffCommand request, ServerCallContext context)
    {
        _lifecycle.EnsureCanShutdown();
        if (_datasetSink is null) return new Acknowledgement { Accepted = true, Revision = request.CommandRevision };
        var drained = await _datasetSink.DrainForHandoffAsync();
        if (!drained || _datasetSink.HasPendingWork)
        {
            return new Acknowledgement
            {
                Accepted = false,
                Revision = request.CommandRevision,
                Reason = "Dataset writer retained pending records after drain.",
            };
        }
        return new Acknowledgement { Accepted = true, Revision = request.CommandRevision };
    }

    /// <summary>Reactivate old khi rollback trước commit.</summary>
    public override async Task<GenerationStatus> Reactivate(HandoffCommand request, ServerCallContext context)
    {
        if (_datasetSink is not null && !await _datasetSink.ResumeAfterHandoffAsync())
            throw new InvalidOperationException("Dataset writer could not resume after rollback.");
        return await _lifecycle.Reactivate(request);
    }

    /// <summary>Danh sách request còn trong priority queue cho UI relay.</summary>
    public override Task<QueuedList> ListQueued(StatusRequest request, ServerCallContext context)
    {
        var result = new QueuedList();
        result.Requests.AddRange(_queue.Snapshot().Select(r => new QueuedReply
        {
            Id = r.Id,
            Model = r.Model,
            Priority = r.Priority switch
            {
                CoreRequestPriority.Highest => ContractsRequestPriority.Highest,
                CoreRequestPriority.High => ContractsRequestPriority.High,
                _ => ContractsRequestPriority.Normal,
            },
            Found = true,
        }));
        return Task.FromResult(result);
    }

    /// <summary>Đọc một request còn trong queue theo id.</summary>
    public override Task<QueuedReply> GetQueued(QueuedLookup request, ServerCallContext context)
    {
        var found = _queue.Snapshot().FirstOrDefault(r => r.Id == request.RequestId);
        return Task.FromResult(found is null
            ? new QueuedReply { Found = false }
            : new QueuedReply
            {
                Id = found.Id,
                Model = found.Model,
                Priority = found.Priority switch
                {
                    CoreRequestPriority.Highest => ContractsRequestPriority.Highest,
                    CoreRequestPriority.High => ContractsRequestPriority.High,
                    _ => ContractsRequestPriority.Normal,
                },
                Found = true,
            });
    }

    /// <summary>Áp dụng revision cấu hình idempotent và phát event không chứa secret.</summary>
    public override Task<Acknowledgement> InvalidateConfiguration(ConfigurationRevision request,
        ServerCallContext context)
    {
        if (request.Revision > _configurationRevision)
        {
            foreach (var area in request.ChangedAreas)
            {
                switch (area)
                {
                    case "settings":
                        if (_settings is IReloadableSettings reloadable) reloadable.Reload();
                        break;
                    case "client_keys": _authCache.Invalidate(); break;
                    case "providers":
                    case "proxies": _proxyPool.Invalidate(); break;
                    case "quota":
                        if (_quotaGate is ProviderQuotaGate quota) quota.InvalidateAll();
                        break;
                }
                _eventBus.Publish("configuration", Google.Protobuf.ByteString.CopyFromUtf8(
                    System.Text.Json.JsonSerializer.Serialize(new { request.Revision, area })));
            }
            _configurationRevision = request.Revision;
        }
        return Task.FromResult(new Acknowledgement
        {
            Accepted = true,
            Revision = _configurationRevision,
        });
    }

    /// <summary>Relay event journal với generation identity do control channel xác nhận.</summary>
    public override async Task WatchEvents(EventsRequest request,
        IServerStreamWriter<KeeperEvent> responseStream, ServerCallContext context)
    {
        foreach (var item in _eventBus.Snapshot(request.AfterEventId, request.EventAreas))
        {
            item.GenerationId = request.GenerationId;
            await responseStream.WriteAsync(item);
        }
    }

    /// <summary>Dừng process sau khi generation đã được phép retire.</summary>
    public override Task<Acknowledgement> Shutdown(HandoffCommand request, ServerCallContext context)
    {
        _lifecycle.EnsureCanShutdown();
        _ = Task.Run(_lifetime.StopApplication);
        return Task.FromResult(new Acknowledgement { Accepted = true });
    }

    /// <summary>Trả snapshot queue/execution của generation hiện tại.</summary>
    public override Task<GenerationStatus> GetStatus(StatusRequest request, ServerCallContext context) =>
        Task.FromResult(_lifecycle.GetStatus(request.GenerationId));
}
