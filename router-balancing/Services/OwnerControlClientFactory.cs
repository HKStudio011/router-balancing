using System.Diagnostics;
using Grpc.Core;
using System.Text.Json;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Storage;
using RouterBalancing.SocketOwner.ControlPlane;

namespace router_balancing.Services;

/// <summary>Khởi động Owner khi cần rồi tạo authenticated remote control client cho MAUI.</summary>
public sealed class OwnerControlClientFactory : IOwnerControlClient, IDisposable
{
    private readonly string _launchSettingsPath;
    private readonly string _currentPayloadRoot;
    private readonly SemaphoreSlim _sync = new(1, 1);
    private IOwnerControlClient? _client;
    private readonly IAppSettingsService? _appSettings;
    private Guid _lastEpoch;
    private bool _expectNewEpoch;
    private static readonly JsonSerializerOptions LaunchSettingsJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Dùng launch record trong AppData; test có thể truyền path riêng.</summary>
    public OwnerControlClientFactory(string? launchSettingsPath = null,
        IAppSettingsService? appSettings = null, string? currentPayloadRoot = null)
    {
        _appSettings = appSettings;
        _launchSettingsPath = launchSettingsPath ?? Path.Combine(
            StoragePathProvider.GetRuntimeDirectory(), "owner-launch.json");
        _currentPayloadRoot = currentPayloadRoot is not null
            ? Path.GetFullPath(currentPayloadRoot)
            : ResolveCurrentPayloadRoot(AppContext.BaseDirectory);
    }

    internal static string ResolveCurrentPayloadRoot(string appBaseDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(appBaseDirectory);
        var directory = new DirectoryInfo(Path.GetFullPath(appBaseDirectory));
        return directory.Name.Equals("App", StringComparison.OrdinalIgnoreCase) && directory.Parent is not null
            ? directory.Parent.FullName
            : directory.FullName;
    }

    private async Task<IOwnerControlClient> GetClientCoreAsync(CancellationToken cancellationToken)
    {
        if (_client is not null) return _client;
        var settings = File.Exists(_launchSettingsPath)
            ? ParseLaunchSettings(await File.ReadAllTextAsync(_launchSettingsPath, cancellationToken))
            : null;
        var roleDirectory = settings?.RoleDirectory ?? Path.Combine(
            StoragePathProvider.GetRuntimeDirectory(), "runtime");
        var roleBootstrap = new OwnerRoleBootstrap(roleDirectory);
        try
        {
            var existing = await roleBootstrap.ReadCurrentAsync(OwnerRole.Ui, cancellationToken);
            var rejectedEpoch = existing.OwnerEpoch;
            if (_expectNewEpoch && rejectedEpoch == _lastEpoch)
                await Task.Delay(500, cancellationToken);
            else
            {
                var client = new OwnerControlGrpcClient(existing);
                try
                {
                    await client.GetStatusAsync(cancellationToken)
                        .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
                    _client = client;
                    _expectNewEpoch = false;
                    _lastEpoch = rejectedEpoch;
                    return _client;
                }
                catch (Exception ex) when (ex is RpcException or TimeoutException)
                {
                    _lastEpoch = rejectedEpoch;
                    _expectNewEpoch = true;
                    client.Dispose();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            }
        }
        catch (InvalidDataException)
        {
            // Chưa có role record; launch record sẽ quyết định initial Owner payload.
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (settings is null) StartCurrentOwner(roleDirectory);
        else StartOwner(settings);
        var connection = await WaitForRoleAsync(roleBootstrap, TimeSpan.FromMinutes(2),
            _expectNewEpoch ? _lastEpoch : null, cancellationToken);
        var verified = await VerifyClientAsync(connection, TimeSpan.FromMinutes(2), cancellationToken);
        _client = verified;
        _expectNewEpoch = false;
        _lastEpoch = connection.OwnerEpoch;
        return _client;
    }

    private async Task<T> WithClientAsync<T>(Func<IOwnerControlClient, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        await _sync.WaitAsync(cancellationToken);
        try
        {
            var client = await GetClientCoreAsync(cancellationToken);
            return await operation(client);
        }
        finally
        {
            _sync.Release();
        }
    }

    internal static OwnerLaunchSettings ParseLaunchSettings(string json)
    {
        OwnerLaunchSettings? settings;
        try
        {
            settings = JsonSerializer.Deserialize<OwnerLaunchSettings>(json, LaunchSettingsJsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Owner launch settings are invalid.", ex);
        }
        if (settings is null
            || string.IsNullOrWhiteSpace(settings.OwnerExecutablePath)
            || string.IsNullOrWhiteSpace(settings.GenerationDirectory)
            || string.IsNullOrWhiteSpace(settings.PackagePath)
            || string.IsNullOrWhiteSpace(settings.SignaturePath)
            || string.IsNullOrWhiteSpace(settings.PublicKeyBase64)
            || string.IsNullOrWhiteSpace(settings.RoleDirectory)
            || !Path.IsPathRooted(settings.OwnerExecutablePath)
            || !Path.IsPathRooted(settings.GenerationDirectory)
            || !Path.IsPathRooted(settings.PackagePath)
            || !Path.IsPathRooted(settings.SignaturePath)
            || !Path.IsPathRooted(settings.RoleDirectory)
            || settings.Port is <= 0 or > 65535)
        {
            throw new InvalidDataException("Owner launch settings are incomplete.");
        }
        return settings;
    }

    internal static string ResolveCurrentOwnerExecutable(string payloadRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(payloadRoot);
        var root = Path.GetFullPath(payloadRoot);
        var owner = Path.Combine(root, "Owner", "RouterBalancing.SocketOwner.exe");
        if (!File.Exists(owner)) throw new InvalidDataException("Current payload Owner executable is missing.");
        return owner;
    }

    private void StartCurrentOwner(string roleDirectory)
    {
        var owner = ResolveCurrentOwnerExecutable(_currentPayloadRoot);
        var start = new ProcessStartInfo
        {
            FileName = owner,
            WorkingDirectory = Path.GetDirectoryName(owner)!,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("--generation-dir");
        start.ArgumentList.Add(_currentPayloadRoot);
        start.ArgumentList.Add("--current-payload");
        start.ArgumentList.Add("true");
        start.ArgumentList.Add("--port");
        start.ArgumentList.Add((_appSettings?.Port ?? 5280).ToString());
        if (_appSettings?.LanAccess == true)
        {
            start.ArgumentList.Add("--lan-access");
            start.ArgumentList.Add("true");
        }
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = StoragePathProvider.GetDataDirectory();
        start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = Directory.GetParent(roleDirectory)?.FullName
            ?? throw new InvalidDataException("Owner role directory has no parent.");
        TraceOwnerStart(roleDirectory, "CurrentStartRequested");
        _ = Process.Start(start) ?? throw new InvalidOperationException("Socket Owner could not be started.");
        TraceOwnerStart(roleDirectory, "StartReturned");
    }

    private void StartOwner(OwnerLaunchSettings settings)
    {
        var workingDirectory = Path.GetDirectoryName(settings.OwnerExecutablePath);
        if (string.IsNullOrEmpty(workingDirectory))
            throw new InvalidDataException("Owner executable directory is missing.");
        var start = new ProcessStartInfo
        {
            FileName = settings.OwnerExecutablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("--generation-dir");
        start.ArgumentList.Add(settings.GenerationDirectory);
        if (settings.CurrentPayload)
        {
            start.ArgumentList.Add("--current-payload");
            start.ArgumentList.Add("true");
        }
        start.ArgumentList.Add("--package");
        start.ArgumentList.Add(settings.PackagePath);
        start.ArgumentList.Add("--signature");
        start.ArgumentList.Add(settings.SignaturePath);
        start.ArgumentList.Add("--public-key");
        start.ArgumentList.Add(settings.PublicKeyBase64);
        start.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = settings.PublicKeyBase64;
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = StoragePathProvider.GetDataDirectory();
        start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = Directory.GetParent(settings.RoleDirectory)?.FullName
            ?? throw new InvalidDataException("Owner role directory has no parent.");
        start.ArgumentList.Add("--port");
        start.ArgumentList.Add((_appSettings?.Port ?? settings.Port).ToString());
        if (_appSettings?.LanAccess == true || settings.LanAccess)
        {
            start.ArgumentList.Add("--lan-access");
            start.ArgumentList.Add("true");
        }
        TraceOwnerStart(settings.RoleDirectory, "StartRequested");
        _ = Process.Start(start) ?? throw new InvalidOperationException("Socket Owner could not be started.");
        TraceOwnerStart(settings.RoleDirectory, "StartReturned");
    }

    private static void TraceOwnerStart(string roleDirectory, string stage)
    {
        try
        {
            File.AppendAllText(Path.Combine(roleDirectory, "owner-client-start.log"),
                $"{DateTime.UtcNow:O} {stage}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Trace không được thay đổi Owner startup outcome.
        }
    }

    private static async Task<OwnerRoleConnection> WaitForRoleAsync(OwnerRoleBootstrap bootstrap,
        TimeSpan timeout, Guid? differentFrom = null, CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var connection = await bootstrap.ReadCurrentAsync(OwnerRole.Ui, cancellationToken);
                if (differentFrom is null || connection.OwnerEpoch != differentFrom) return connection;
            }
            catch (InvalidDataException) { }
            await Task.Delay(100, cancellationToken);
        }
        throw new TimeoutException("Socket Owner did not publish a fresh role record.");
    }

    private static async Task<OwnerControlGrpcClient> VerifyClientAsync(OwnerRoleConnection connection,
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = new OwnerControlGrpcClient(connection);
            try
            {
                await candidate.GetStatusAsync(cancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
                return candidate;
            }
            catch (Exception ex) when (ex is RpcException or TimeoutException)
            {
                candidate.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Delay(100, cancellationToken);
            }
            catch
            {
                candidate.Dispose();
                throw;
            }
        }
        throw new TimeoutException("Owner role client could not be verified.");
    }

    public Task<GenerationStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        WithClientAsync(client => client.GetStatusAsync(cancellationToken), cancellationToken);
    public Task<QueuedList> ListQueuedAsync(CancellationToken cancellationToken = default) =>
        WithClientAsync(client => client.ListQueuedAsync(cancellationToken), cancellationToken);
    public Task<QueuedReply> GetQueuedAsync(string requestId, CancellationToken cancellationToken = default) =>
        WithClientAsync(client => client.GetQueuedAsync(requestId, cancellationToken), cancellationToken);
    public Task<CancelResponse> CancelAsync(string requestId, CancellationToken cancellationToken = default) =>
        WithClientAsync(client => client.CancelAsync(requestId, cancellationToken), cancellationToken);
    public Task<SetPriorityResponse> SetPriorityAsync(string requestId, RequestPriority priority,
        CancellationToken cancellationToken = default) =>
        WithClientAsync(client => client.SetPriorityAsync(requestId, priority, cancellationToken), cancellationToken);
    public Task<bool> InvalidateConfigurationAsync(ulong revision,
        IReadOnlyCollection<string> changedAreas) =>
        WithClientAsync(client => client.InvalidateConfigurationAsync(revision, changedAreas));
    public Task<IReadOnlyList<KeeperEvent>> WatchEventsAsync(ulong afterEventId,
        IReadOnlyCollection<string> areas, string? generationId = null,
        CancellationToken cancellationToken = default) =>
        WithClientAsync(client => client.WatchEventsAsync(afterEventId, areas, generationId, cancellationToken), cancellationToken);
    public Task<Acknowledgement> StopListenerAsync(CancellationToken cancellationToken = default) =>
        WithClientAsync(client => client.StopListenerAsync(cancellationToken), cancellationToken);

    /// <summary>Reset channel để restart dùng settings/LAN/port mới.</summary>
    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        await _sync.WaitAsync(cancellationToken);
        try
        {
            if (_client is OwnerControlGrpcClient remote) remote.Dispose();
            _expectNewEpoch = true;
            _client = null;
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <summary>Compatibility surface cho caller đồng bộ; restart phải dùng <see cref="ResetAsync"/>.</summary>
    public void Reset() => ResetAsync().GetAwaiter().GetResult();

    /// <summary>Đóng client channel nhưng không kill Owner/Keeper.</summary>
    public void Dispose()
    {
        _sync.Wait();
        try
        {
            if (_client is OwnerControlGrpcClient remote) remote.Dispose();
        }
        finally
        {
            _sync.Release();
        }
        _sync.Dispose();
    }

    /// <summary>Launch metadata không chứa secret; role capability vẫn nằm trong DPAPI records.</summary>
    public sealed record OwnerLaunchSettings(string OwnerExecutablePath, string GenerationDirectory,
        string PackagePath, string SignaturePath, string PublicKeyBase64, int Port, string RoleDirectory,
        bool LanAccess = false, bool CurrentPayload = false);
}
