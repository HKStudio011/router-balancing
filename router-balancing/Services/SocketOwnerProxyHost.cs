using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Server;
using RouterBalancing.Core.Settings;
using RouterBalancing.SocketOwner.ControlPlane;
using ContractsRequestPriority = RouterBalancing.Contracts.Keeper.V1.RequestPriority;
using CoreRequestPriority = RouterBalancing.Core.Engine.RequestPriority;

namespace router_balancing.Services;

/// <summary>
/// IProxyHost bridge cho MAUI: public request đi qua Socket Owner thay vì Kestrel trong process UI.
/// </summary>
public sealed class SocketOwnerProxyHost : IProxyHost
{
    private readonly IOwnerControlClient _control;
    private readonly IAppSettingsService _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _isRunning;
    private bool _disposed;

    /// <summary>Tạo bridge với generation pipe factory phù hợp test hoặc production launcher.</summary>
    public SocketOwnerProxyHost(IOwnerControlClient control, IAppSettingsService settings,
        Func<Guid, string>? pipeName = null)
    {
        _control = control;
        _settings = settings;
    }

    /// <inheritdoc/>
    public int? Port { get; private set; }

    /// <inheritdoc/>
    public bool IsRunning => _isRunning;

    /// <inheritdoc/>
    public event Action? StateChanged;

    /// <inheritdoc/>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await StartCoreAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken = default)
    {
        if (_isRunning) return;
        await _control.GetStatusAsync(cancellationToken);
        _isRunning = true;
        Port = _settings.Port;
        StateChanged?.Invoke();
    }

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await StopCoreAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken = default)
    {
        if (!_isRunning) return;
        cancellationToken.ThrowIfCancellationRequested();
        // Shutdown là operator action không hủy giữa chừng: sau dispatch phải chờ ACK để
        // host state khớp backend. Caller vẫn hủy được restart ngay sau bước stop này.
        await _control.StopListenerAsync(CancellationToken.None);
        _isRunning = false;
        Port = null;
        StateChanged?.Invoke();
    }

    /// <summary>UI detach giữ Owner/Keeper sống; không thay đổi public listener.</summary>
    public async Task DetachAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _isRunning = false;
            Port = null;
            StateChanged?.Invoke();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await StopCoreAsync(cancellationToken);
            if (_control is OwnerControlClientFactory factory) await factory.ResetAsync(cancellationToken);
            await StartCoreAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<QueuedTraceItem> QueuedSnapshot() => _control.ListQueuedAsync()
        .GetAwaiter().GetResult().Requests
        .Select(r => new QueuedTraceItem(r.Id, r.Model)).ToList();

    /// <inheritdoc/>
    public async Task<IReadOnlyList<QueuedTraceItem>> QueuedSnapshotAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _control.ListQueuedAsync(cancellationToken);
        return result.Requests.Select(r => new QueuedTraceItem(r.Id, r.Model)).ToList();
    }

    /// <inheritdoc/>
    public RequestCancelResult CancelRequest(string id)
    {
        if (!_isRunning) return RequestCancelResult.NotRunning;
        return _control.CancelAsync(id).GetAwaiter().GetResult().Result switch
        {
            CancelResponse.Types.Result.Cancelled => RequestCancelResult.Cancelled,
            CancelResponse.Types.Result.NotCancellable => RequestCancelResult.NotCancellable,
            _ => RequestCancelResult.NotFound,
        };
    }

    /// <inheritdoc/>
    public async Task<RequestCancelResult> CancelRequestAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_isRunning) return RequestCancelResult.NotRunning;
        var response = await _control.CancelAsync(id, cancellationToken);
        return response.Result switch
        {
            CancelResponse.Types.Result.Cancelled => RequestCancelResult.Cancelled,
            CancelResponse.Types.Result.NotCancellable => RequestCancelResult.NotCancellable,
            _ => RequestCancelResult.NotFound,
        };
    }

    /// <inheritdoc/>
    public QueuedRequestInfo? TryGetQueued(string id)
    {
        if (!_isRunning) return null;
        var queued = _control.GetQueuedAsync(id).GetAwaiter().GetResult();
        if (!queued.Found) return null;
        return new QueuedRequestInfo(queued.Id, queued.Model, queued.Priority switch
        {
            ContractsRequestPriority.Highest => CoreRequestPriority.Highest,
            ContractsRequestPriority.High => CoreRequestPriority.High,
            _ => CoreRequestPriority.Normal,
        });
    }

    /// <inheritdoc/>
    public async Task<QueuedRequestInfo?> TryGetQueuedAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_isRunning) return null;
        var queued = await _control.GetQueuedAsync(id, cancellationToken);
        if (!queued.Found) return null;
        return new QueuedRequestInfo(queued.Id, queued.Model, queued.Priority switch
        {
            ContractsRequestPriority.Highest => CoreRequestPriority.Highest,
            ContractsRequestPriority.High => CoreRequestPriority.High,
            _ => CoreRequestPriority.Normal,
        });
    }

    /// <inheritdoc/>
    public RequestPriorityResult SetRequestPriority(string id, CoreRequestPriority priority)
    {
        if (!_isRunning) return RequestPriorityResult.NotRunning;
        var contract = priority switch
        {
            CoreRequestPriority.Highest => ContractsRequestPriority.Highest,
            CoreRequestPriority.High => ContractsRequestPriority.High,
            _ => ContractsRequestPriority.Normal,
        };
        return _control.SetPriorityAsync(id, contract).GetAwaiter().GetResult().Result switch
        {
            SetPriorityResponse.Types.Result.Updated => RequestPriorityResult.Updated,
            SetPriorityResponse.Types.Result.NotUpdatable => RequestPriorityResult.NotUpdatable,
            _ => RequestPriorityResult.NotFound,
        };
    }

    /// <inheritdoc/>
    public async Task<RequestPriorityResult> SetRequestPriorityAsync(string id, CoreRequestPriority priority,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_isRunning) return RequestPriorityResult.NotRunning;
        var contract = priority switch
        {
            CoreRequestPriority.Highest => ContractsRequestPriority.Highest,
            CoreRequestPriority.High => ContractsRequestPriority.High,
            _ => ContractsRequestPriority.Normal,
        };
        var response = await _control.SetPriorityAsync(id, contract, cancellationToken);
        return response.Result switch
        {
            SetPriorityResponse.Types.Result.Updated => RequestPriorityResult.Updated,
            SetPriorityResponse.Types.Result.NotUpdatable => RequestPriorityResult.NotUpdatable,
            _ => RequestPriorityResult.NotFound,
        };
    }

    /// <inheritdoc/>
    public int GetTotalInFlight() => _isRunning ? _control.GetStatusAsync().GetAwaiter().GetResult().InFlightCount : 0;

    /// <inheritdoc/>
    public async Task<int> GetTotalInFlightAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_isRunning) return 0;
        var status = await _control.GetStatusAsync(cancellationToken);
        return status.InFlightCount;
    }

    /// <inheritdoc/>
    public int GetTotalPendingWork() => _isRunning
        ? _control.GetStatusAsync().GetAwaiter().GetResult() is { } status
            ? status.InFlightCount + status.UnsettledResponseCount
            : 0
        : 0;

    /// <inheritdoc/>
    public async Task<int> GetTotalPendingWorkAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_isRunning) return 0;
        var status = await _control.GetStatusAsync(cancellationToken);
        return status.InFlightCount + status.UnsettledResponseCount;
    }

    /// <inheritdoc/>
    public Task<bool> TryWriteQueueSnapshotAsync() =>
        // Generational handoff giữ request trong Socket Owner; không restore bằng surrogate context.
        Task.FromResult(true);

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await DetachAsync();
        _gate.Dispose();
        GC.SuppressFinalize(this);
    }
}
