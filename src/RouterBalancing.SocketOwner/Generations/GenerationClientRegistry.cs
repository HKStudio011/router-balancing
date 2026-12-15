using Grpc.Core;
using Grpc.Net.Client;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.SocketOwner.Handoff;
using RouterBalancing.SocketOwner.Requests;

namespace RouterBalancing.SocketOwner.Generations;

/// <summary>Một generation đang được Owner dùng để phục vụ public requests.</summary>
public sealed class GenerationClient : IDisposable
{
    internal GenerationClient(Guid id, GrpcChannel channel, string? releaseId = null,
        GenerationBootstrap? reconnect = null)
    {
        Id = id;
        ReleaseId = releaseId ?? "current";
        Reconnect = reconnect;
        Channel = channel;
        Requests = new KeeperRequestService.KeeperRequestServiceClient(channel);
        Control = new KeeperControlService.KeeperControlServiceClient(channel);
    }

    /// <summary>Reconnect metadata chỉ giữ trong memory cho Owner update, không ghi log/disk.</summary>
    internal GenerationBootstrap? Reconnect { get; }

    /// <summary>Runtime generation identity.</summary>
    public Guid Id { get; }

    /// <summary>Release identity dùng để xác minh migration Owner.</summary>
    public string ReleaseId { get; }

    /// <summary>Channel riêng của generation.</summary>
    public GrpcChannel Channel { get; }

    /// <summary>Data plane client.</summary>
    public KeeperRequestService.KeeperRequestServiceClient Requests { get; }

    /// <summary>Control plane client.</summary>
    public KeeperControlService.KeeperControlServiceClient Control { get; }

    /// <inheritdoc/>
    public void Dispose() => Channel.Dispose();
}

/// <summary>Đăng ký và giữ generation hiện tại cho single-generation operation.</summary>
public sealed class GenerationClientRegistry : IDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<Guid, GenerationClient> _generations = [];
    private readonly Dictionary<Guid, HoldingCapacityLimiter> _holdingCapacities = [];
    private readonly Dictionary<Guid, int> _submissionCounts = [];
    private readonly Dictionary<Guid, int> _publicWriterCounts = [];
    private readonly int _holdingRequestLimit;
    private readonly long _holdingBufferedByteLimit;
    private GenerationClient? _current;
    private GenerationClient? _ingress;
    private long _admissionOrder;
    private bool _disposed;
    private bool _paused;
    private readonly PublicHttp.PublicBodyBufferGate _bodyBufferGate = new();

    /// <summary>Tạo registry với pipe hiện tại và giới hạn Holding hữu hạn.</summary>
    public GenerationClientRegistry(string? currentPipe = null,
        int holdingRequestLimit = HoldingCapacityLimiter.MaxRequests,
        long holdingBufferedByteLimit = HoldingCapacityLimiter.MaxBufferedBytes)
    {
        if (holdingRequestLimit <= 0) throw new ArgumentOutOfRangeException(nameof(holdingRequestLimit));
        if (holdingBufferedByteLimit <= 0) throw new ArgumentOutOfRangeException(nameof(holdingBufferedByteLimit));
        CurrentPipe = currentPipe;
        _holdingRequestLimit = holdingRequestLimit;
        _holdingBufferedByteLimit = holdingBufferedByteLimit;
    }

    /// <summary>Ownership registry dùng chung cho request controls và controlled rollback.</summary>
    public ClientExchangeRegistry Exchanges { get; } = new();

    /// <summary>Pipe của generation hiện tại.</summary>
    public string? CurrentPipe { get; }

    /// <summary>Generation đang giữ dispatch lease.</summary>
    public GenerationClient Current
    {
        get
        {
            lock (_sync)
                return _current ?? throw new InvalidOperationException("No generation is registered.");
        }
    }

    /// <summary>Generation đang nhận public requests mới.</summary>
    public GenerationClient Ingress
    {
        get
        {
            lock (_sync)
                return _ingress ?? Current;
        }
    }

    /// <summary>Snapshot mọi generation chưa retire cho control-plane aggregation.</summary>
    public IReadOnlyList<GenerationClient> Snapshot()
    {
        lock (_sync) return _generations.Values.ToArray();
    }

    /// <summary>Kiểm tra generation còn đăng ký hay đã retire.</summary>
    public bool Contains(Guid generationId)
    {
        lock (_sync) return _generations.ContainsKey(generationId);
    }

    /// <summary>Đọc generation theo runtime identity.</summary>
    public GenerationClient Get(Guid generationId)
    {
        lock (_sync)
            return _generations.TryGetValue(generationId, out var generation)
                ? generation
                : throw new InvalidOperationException($"Generation {generationId} is not registered.");
    }

    /// <summary>Chuyển ingress nguyên tử; new Holding nhận một capacity limiter riêng.</summary>
    public void SetIngress(Guid generationId, bool holding = false)
    {
        lock (_sync)
        {
            var generation = Get(generationId);
            if (holding)
                _holdingCapacities[generationId] = new HoldingCapacityLimiter(
                    _holdingRequestLimit, _holdingBufferedByteLimit);
            else
                _holdingCapacities.Remove(generationId);
            _ingress = generation;
        }
    }

    /// <summary>Reserve pre-admission buffer budget trước khi đọc public body.</summary>
    public PublicHttp.PublicBodyBufferGate.Lease? BeginBodyBuffering() => _bodyBufferGate.TryAcquire();

    /// <summary>Chặn admission mới trong planned Owner update, giữ requests hiện có drain.</summary>
    public void PauseIngress()
    {
        lock (_sync) _paused = true;
    }

    /// <summary>Mở lại admission khi update bị hủy trước khi Owner process dừng.</summary>
    public void ResumeIngress()
    {
        lock (_sync) _paused = false;
    }

    /// <summary>Chọn generation, reserve Holding capacity và cấp admission order như một operation.</summary>
    public GenerationAdmission Admit(long bodyBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_sync)
        {
            if (_paused) throw new RpcException(new Status(StatusCode.Unavailable,
                "Owner update is draining new admissions."));
            var generation = _ingress ?? Current;
            _holdingCapacities.TryGetValue(generation.Id, out var capacity);
            capacity?.TryAcquire(bodyBytes);
            var order = checked((ulong)++_admissionOrder);
            _submissionCounts[generation.Id] = _submissionCounts.GetValueOrDefault(generation.Id) + 1;
            _publicWriterCounts[generation.Id] = _publicWriterCounts.GetValueOrDefault(generation.Id) + 1;
            return new GenerationAdmission(generation, order, capacity, bodyBytes,
                ReleaseSubmission, ReleasePublicWriter);
        }
    }

    /// <summary>Đọc Holding counters của một generation nếu nó vẫn đang giữ ingress.</summary>
    public HoldingCapacitySnapshot? GetHoldingCapacity(Guid generationId)
    {
        lock (_sync)
            return _holdingCapacities.TryGetValue(generationId, out var capacity)
                ? new HoldingCapacitySnapshot(capacity.RequestCount, capacity.BufferedBytes)
                : null;
    }

    /// <summary>Chờ mọi pre-fence validation/submission quyết định xong trước Close/Withdraw.</summary>
    public async Task WaitForSubmissionsAsync(Guid generationId, CancellationToken cancellationToken = default)
    {
        while (Count(_submissionCounts, generationId) > 0)
            await Task.Delay(10, cancellationToken);
    }

    /// <summary>Chờ public response writers của old kết thúc trước activation/retire.</summary>
    public async Task WaitForPublicWritersAsync(Guid generationId, CancellationToken cancellationToken = default)
    {
        while (Count(_publicWriterCounts, generationId) > 0)
            await Task.Delay(10, cancellationToken);
    }

    private int Count(Dictionary<Guid, int> counters, Guid generationId)
    {
        lock (_sync) return counters.GetValueOrDefault(generationId);
    }

    private void ReleaseSubmission(GenerationAdmission admission)
    {
        lock (_sync)
        {
            if (_submissionCounts.TryGetValue(admission.Generation.Id, out var count) && count > 0)
                _submissionCounts[admission.Generation.Id] = count - 1;
        }
    }

    private void ReleasePublicWriter(GenerationAdmission admission)
    {
        lock (_sync)
        {
            if (_publicWriterCounts.TryGetValue(admission.Generation.Id, out var count) && count > 0)
                _publicWriterCounts[admission.Generation.Id] = count - 1;
        }
    }

    /// <summary>Chuyển dispatch lease sang generation mới.</summary>
    public void SetDispatchOwner(Guid generationId)
    {
        lock (_sync) _current = Get(generationId);
    }

    /// <summary>Chỉ bỏ Holding cap cho admission mới sau khi new đã acknowledge Active.</summary>
    public void MarkActive(Guid generationId)
    {
        lock (_sync) _holdingCapacities.Remove(generationId);
    }

    /// <summary>Retire và dispose generation sau khi đã sealed.</summary>
    public void Retire(Guid generationId)
    {
        lock (_sync)
        {
            if (_generations.Remove(generationId, out var generation)) generation.Dispose();
            _holdingCapacities.Remove(generationId);
            if (_current?.Id == generationId) _current = null;
            if (_ingress?.Id == generationId) _ingress = null;
        }
    }

    /// <summary>Handshake, validate rồi activate generation duy nhất.</summary>
    public async Task RegisterAsync(Guid generationId, string pipeName, string? capability = null,
        string? releaseId = null, long? processStartedUtcTicks = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var channel = KeeperChannelFactory.Create(pipeName, capability,
            capability is null ? null : generationId);
        var candidate = new GenerationClient(generationId, channel, releaseId,
            new GenerationBootstrap(pipeName, generationId, capability ?? string.Empty,
                processStartedUtcTicks ?? DateTime.UtcNow.Ticks, ReleaseId: releaseId ?? "current"));
        bool standalone;
        lock (_sync) standalone = _current is null;
        try
        {
            var handshake = await candidate.Control.HandshakeAsync(new HandshakeRequest
            {
                ProtocolMajor = 1,
                GenerationId = generationId.ToString(),
                ReleaseId = releaseId ?? "current",
                ProcessStartedUtcTicks = processStartedUtcTicks ?? DateTime.UtcNow.Ticks,
            });
            var negotiation = ProtocolNegotiator.Negotiate(1, 0,
                handshake.ProtocolMajor, handshake.ProtocolMinor,
                ["execute"], handshake.Capabilities);
            if (!handshake.Compatible || !negotiation.Compatible)
                throw new InvalidOperationException($"Generation is incompatible: {handshake.RejectionReason}");
            if (standalone)
                await candidate.Control.ReactivateAsync(new HandoffCommand
                {
                    HandoffId = "standalone",
                    HandoffEpoch = 1,
                    CommandRevision = 1,
                    GenerationId = generationId.ToString(),
                });

            lock (_sync)
            {
                _generations[generationId] = candidate;
                _current ??= candidate;
                _ingress ??= candidate;
            }
        }
        catch
        {
            candidate.Dispose();
            throw;
        }
    }

    /// <summary>Admission order toàn cục cho request mới.</summary>
    public ulong NextAdmissionOrder() => (ulong)System.Threading.Interlocked.Increment(ref _admissionOrder);

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var generation in _generations.Values) generation.Dispose();
            _generations.Clear();
            _holdingCapacities.Clear();
            _current = null;
            _ingress = null;
        }
    }
}
