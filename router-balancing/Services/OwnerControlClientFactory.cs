using System.Diagnostics;
using Grpc.Core;
using System.Text.Json;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Settings;
using RouterBalancing.SocketOwner.ControlPlane;

namespace router_balancing.Services;

/// <summary>Khởi động Owner khi cần rồi tạo authenticated remote control client cho MAUI.</summary>
public sealed class OwnerControlClientFactory : IOwnerControlClient, IDisposable
{
    private readonly string _launchSettingsPath;
    private readonly SemaphoreSlim _sync = new(1, 1);
    private IOwnerControlClient? _client;
    private readonly IAppSettingsService? _appSettings;
    private Guid _lastEpoch;
    private bool _expectNewEpoch;

    /// <summary>Dùng launch record trong AppData; test có thể truyền path riêng.</summary>
    public OwnerControlClientFactory(string? launchSettingsPath = null,
        IAppSettingsService? appSettings = null)
    {
        _appSettings = appSettings;
        _launchSettingsPath = launchSettingsPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "router-balancing", "owner-launch.json");
    }

    private async Task<IOwnerControlClient> GetClientAsync()
    {
        if (_client is not null) return _client;
        await _sync.WaitAsync();
        try
        {
            if (_client is not null) return _client;
            var settings = File.Exists(_launchSettingsPath)
                ? JsonSerializer.Deserialize<OwnerLaunchSettings>(await File.ReadAllTextAsync(_launchSettingsPath))
                : null;
            var roleDirectory = settings?.RoleDirectory ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "router-balancing", "runtime");
            var roleBootstrap = new OwnerRoleBootstrap(roleDirectory);
            try
            {
                var existing = await roleBootstrap.ReadCurrentAsync(OwnerRole.Ui);
                var rejectedEpoch = existing.OwnerEpoch;
                if (_expectNewEpoch && rejectedEpoch == _lastEpoch)
                    await Task.Delay(500);
                else
                {
                    var client = new OwnerControlGrpcClient(existing);
                    try
                    {
                        await client.GetStatusAsync().WaitAsync(TimeSpan.FromSeconds(2));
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
                    }
                }
            }
            catch (InvalidDataException)
            {
                // Chưa có role record; launch record sẽ quyết định initial Owner payload.
            }
            if (settings is null)
                throw new InvalidOperationException("Owner is offline and launch settings are missing.");
            StartOwner(settings);
            var connection = await WaitForRoleAsync(roleBootstrap, TimeSpan.FromSeconds(30),
                _expectNewEpoch ? _lastEpoch : null);
            var verified = await VerifyClientAsync(connection, TimeSpan.FromSeconds(30));
            _client = verified;
            _expectNewEpoch = false;
            _lastEpoch = connection.OwnerEpoch;
            return _client;
        }
        finally
        {
            _sync.Release();
        }
    }

    private void StartOwner(OwnerLaunchSettings settings)
    {
        var start = new ProcessStartInfo
        {
            FileName = settings.OwnerExecutablePath,
            WorkingDirectory = Path.GetDirectoryName(settings.OwnerExecutablePath)!,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("--generation-dir");
        start.ArgumentList.Add(settings.GenerationDirectory);
        start.ArgumentList.Add("--package");
        start.ArgumentList.Add(settings.PackagePath);
        start.ArgumentList.Add("--signature");
        start.ArgumentList.Add(settings.SignaturePath);
        start.ArgumentList.Add("--public-key");
        start.ArgumentList.Add(settings.PublicKeyBase64);
        start.ArgumentList.Add("--port");
        start.ArgumentList.Add((_appSettings?.Port ?? settings.Port).ToString());
        if (_appSettings?.LanAccess == true || settings.LanAccess)
        {
            start.ArgumentList.Add("--lan-access");
            start.ArgumentList.Add("true");
        }
        _ = Process.Start(start) ?? throw new InvalidOperationException("Socket Owner could not be started.");
    }

    private static async Task<OwnerRoleConnection> WaitForRoleAsync(OwnerRoleBootstrap bootstrap,
        TimeSpan timeout, Guid? differentFrom = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var connection = await bootstrap.ReadCurrentAsync(OwnerRole.Ui);
                if (differentFrom is null || connection.OwnerEpoch != differentFrom) return connection;
            }
            catch (InvalidDataException) { }
            await Task.Delay(100);
        }
        throw new TimeoutException("Socket Owner did not publish a fresh role record.");
    }

    private static async Task<OwnerControlGrpcClient> VerifyClientAsync(OwnerRoleConnection connection,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var candidate = new OwnerControlGrpcClient(connection);
            try
            {
                await candidate.GetStatusAsync().WaitAsync(TimeSpan.FromSeconds(2));
                return candidate;
            }
            catch (Exception ex) when (ex is RpcException or TimeoutException)
            {
                candidate.Dispose();
                await Task.Delay(100);
            }
        }
        throw new TimeoutException("Owner role client could not be verified.");
    }

    public async Task<GenerationStatus> GetStatusAsync() => await (await GetClientAsync()).GetStatusAsync();
    public async Task<QueuedList> ListQueuedAsync() => await (await GetClientAsync()).ListQueuedAsync();
    public async Task<QueuedReply> GetQueuedAsync(string requestId) => await (await GetClientAsync()).GetQueuedAsync(requestId);
    public async Task<CancelResponse> CancelAsync(string requestId) => await (await GetClientAsync()).CancelAsync(requestId);
    public async Task<SetPriorityResponse> SetPriorityAsync(string requestId, RequestPriority priority) =>
        await (await GetClientAsync()).SetPriorityAsync(requestId, priority);
    public async Task<bool> InvalidateConfigurationAsync(ulong revision,
        IReadOnlyCollection<string> changedAreas) =>
        await (await GetClientAsync()).InvalidateConfigurationAsync(revision, changedAreas);
    public async Task<IReadOnlyList<KeeperEvent>> WatchEventsAsync(ulong afterEventId,
        IReadOnlyCollection<string> areas) =>
        await (await GetClientAsync()).WatchEventsAsync(afterEventId, areas);
    public async Task<Acknowledgement> StopListenerAsync() => await (await GetClientAsync()).StopListenerAsync();

    /// <summary>Reset channel để restart dùng settings/LAN/port mới.</summary>
    public void Reset()
    {
        if (_client is OwnerControlGrpcClient remote) remote.Dispose();
        _expectNewEpoch = true;
        _client = null;
    }

    /// <summary>Đóng client channel nhưng không kill Owner/Keeper.</summary>
    public void Dispose()
    {
        if (_client is OwnerControlGrpcClient remote) remote.Dispose();
        _sync.Dispose();
    }

    /// <summary>Launch metadata không chứa secret; role capability vẫn nằm trong DPAPI records.</summary>
    public sealed record OwnerLaunchSettings(string OwnerExecutablePath, string GenerationDirectory,
        string PackagePath, string SignaturePath, string PublicKeyBase64, int Port, string RoleDirectory,
        bool LanAccess = false);
}
