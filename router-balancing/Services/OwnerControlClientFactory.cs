using System.Diagnostics;
using System.Text.Json;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.SocketOwner.ControlPlane;

namespace router_balancing.Services;

/// <summary>Khởi động Owner khi cần rồi tạo authenticated remote control client cho MAUI.</summary>
public sealed class OwnerControlClientFactory : IOwnerControlClient, IDisposable
{
    private readonly string _launchSettingsPath;
    private readonly SemaphoreSlim _sync = new(1, 1);
    private IOwnerControlClient? _client;

    /// <summary>Dùng launch record trong AppData; test có thể truyền path riêng.</summary>
    public OwnerControlClientFactory(string? launchSettingsPath = null) =>
        _launchSettingsPath = launchSettingsPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "router-balancing", "owner-launch.json");

    private async Task<IOwnerControlClient> GetClientAsync()
    {
        if (_client is not null) return _client;
        await _sync.WaitAsync();
        try
        {
            if (_client is not null) return _client;
            var settings = JsonSerializer.Deserialize<OwnerLaunchSettings>(
                await File.ReadAllTextAsync(_launchSettingsPath))
                ?? throw new InvalidOperationException("Owner launch settings are invalid.");
            var roleBootstrap = new OwnerRoleBootstrap(settings.RoleDirectory);
            OwnerRoleConnection connection;
            try
            {
                connection = await roleBootstrap.ReadCurrentAsync(OwnerRole.Ui);
            }
            catch (InvalidDataException)
            {
                StartOwner(settings);
                connection = await WaitForRoleAsync(roleBootstrap, TimeSpan.FromSeconds(30));
            }
            _client = new OwnerControlGrpcClient(connection);
            return _client;
        }
        finally
        {
            _sync.Release();
        }
    }

    private static void StartOwner(OwnerLaunchSettings settings)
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
        start.ArgumentList.Add(settings.Port.ToString());
        _ = Process.Start(start) ?? throw new InvalidOperationException("Socket Owner could not be started.");
    }

    private static async Task<OwnerRoleConnection> WaitForRoleAsync(OwnerRoleBootstrap bootstrap,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try { return await bootstrap.ReadCurrentAsync(OwnerRole.Ui); }
            catch (InvalidDataException) { await Task.Delay(100); }
        }
        throw new TimeoutException("Socket Owner did not publish its role record.");
    }

    public async Task<GenerationStatus> GetStatusAsync() => await (await GetClientAsync()).GetStatusAsync();
    public async Task<QueuedList> ListQueuedAsync() => await (await GetClientAsync()).ListQueuedAsync();
    public async Task<QueuedReply> GetQueuedAsync(string requestId) => await (await GetClientAsync()).GetQueuedAsync(requestId);
    public async Task<CancelResponse> CancelAsync(string requestId) => await (await GetClientAsync()).CancelAsync(requestId);
    public async Task<SetPriorityResponse> SetPriorityAsync(string requestId, RequestPriority priority) =>
        await (await GetClientAsync()).SetPriorityAsync(requestId, priority);

    /// <summary>Đóng client channel nhưng không kill Owner/Keeper.</summary>
    public void Dispose()
    {
        if (_client is OwnerControlGrpcClient remote) remote.Dispose();
        _sync.Dispose();
    }

    /// <summary>Launch metadata không chứa secret; role capability vẫn nằm trong DPAPI records.</summary>
    public sealed record OwnerLaunchSettings(string OwnerExecutablePath, string GenerationDirectory,
        string PackagePath, string SignaturePath, string PublicKeyBase64, int Port, string RoleDirectory);
}
