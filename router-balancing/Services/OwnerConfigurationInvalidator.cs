using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Server;
using RouterBalancing.Core.Settings;
using RouterBalancing.SocketOwner.ControlPlane;

namespace router_balancing.Services;

/// <summary>Relay MAUI mutations tới mọi live generations với revision đơn điệu.</summary>
public sealed class OwnerConfigurationInvalidator : IConfigurationChangeNotifier, IDisposable
{
    private readonly IOwnerControlClient _owner;
    private readonly IAppSettingsService _settings;
    private readonly IClientKeyService _clientKeys;
    private readonly ILogService _log;
    private long _revision;

    /// <summary>Subscribe các nguồn mutation auth/settings thật của MAUI.</summary>
    public OwnerConfigurationInvalidator(IOwnerControlClient owner, IAppSettingsService settings,
        IClientKeyService clientKeys, ILogService log)
    {
        _owner = owner;
        _settings = settings;
        _clientKeys = clientKeys;
        _log = log;
        _settings.SettingsChanged += InvalidateSettings;
        _clientKeys.KeysChanged += InvalidateClientKeys;
    }

    private void InvalidateSettings() => Invalidate(["settings"]);
    private void InvalidateClientKeys() => Invalidate(["client_keys"]);

    /// <summary>Broadcast một area theo revision mới; lỗi được log, không nuốt.</summary>
    public void Invalidate(IReadOnlyCollection<string> areas)
    {
        var revision = (ulong)Interlocked.Increment(ref _revision);
        _ = Task.Run(async () =>
        {
            try
            {
                if (!await _owner.InvalidateConfigurationAsync(revision, areas))
                    _log.Warn($"Configuration invalidation failed: {string.Join(',', areas)}");
            }
            catch (Exception ex)
            {
                _log.Error("Configuration invalidation failed.", ex);
            }
        });
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _settings.SettingsChanged -= InvalidateSettings;
        _clientKeys.KeysChanged -= InvalidateClientKeys;
    }
}
