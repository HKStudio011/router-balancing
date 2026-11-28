using Grpc.Net.Client;
using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.SocketOwner.Generations;

/// <summary>Một generation đang được Owner dùng để phục vụ public requests.</summary>
public sealed class GenerationClient : IDisposable
{
    internal GenerationClient(Guid id, GrpcChannel channel)
    {
        Id = id;
        Channel = channel;
        Requests = new KeeperRequestService.KeeperRequestServiceClient(channel);
        Control = new KeeperControlService.KeeperControlServiceClient(channel);
    }

    /// <summary>Runtime generation identity.</summary>
    public Guid Id { get; }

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
    private GenerationClient? _current;
    private GenerationClient? _ingress;
    private long _admissionOrder;
    private bool _disposed;

    /// <summary>Tạo registry với pipe hiện tại cho fixture hoặc production launcher.</summary>
    public GenerationClientRegistry(string? currentPipe = null) => CurrentPipe = currentPipe;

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

    /// <summary>Đọc generation theo runtime identity.</summary>
    public GenerationClient Get(Guid generationId)
    {
        lock (_sync)
            return _generations.TryGetValue(generationId, out var generation)
                ? generation
                : throw new InvalidOperationException($"Generation {generationId} is not registered.");
    }

    /// <summary>Chuyển ingress sang generation mới mà không đổi dispatch owner.</summary>
    public void SetIngress(Guid generationId)
    {
        lock (_sync) _ingress = Get(generationId);
    }

    /// <summary>Chuyển dispatch lease sang generation mới.</summary>
    public void SetDispatchOwner(Guid generationId)
    {
        lock (_sync) _current = Get(generationId);
    }

    /// <summary>Retire và dispose generation sau khi đã sealed.</summary>
    public void Retire(Guid generationId)
    {
        lock (_sync)
        {
            if (_generations.Remove(generationId, out var generation)) generation.Dispose();
            if (_current?.Id == generationId) _current = null;
            if (_ingress?.Id == generationId) _ingress = null;
        }
    }

    /// <summary>Handshake, validate rồi activate generation duy nhất.</summary>
    public async Task RegisterAsync(Guid generationId, string pipeName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var channel = KeeperChannelFactory.Create(pipeName);
        var candidate = new GenerationClient(generationId, channel);
        try
        {
            var handshake = await candidate.Control.HandshakeAsync(new HandshakeRequest
            {
                ProtocolMajor = 1,
                GenerationId = generationId.ToString(),
                ReleaseId = "current",
                ProcessStartedUtcTicks = DateTime.UtcNow.Ticks,
            });
            var negotiation = ProtocolNegotiator.Negotiate(1, 0,
                handshake.ProtocolMajor, handshake.ProtocolMinor,
                ["execute"], handshake.Capabilities);
            if (!handshake.Compatible || !negotiation.Compatible)
                throw new InvalidOperationException($"Generation is incompatible: {handshake.RejectionReason}");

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
            _current = null;
            _ingress = null;
        }
    }
}
