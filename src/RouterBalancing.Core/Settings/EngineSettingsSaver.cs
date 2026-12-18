namespace RouterBalancing.Core.Settings;

/// <summary>Persist nhóm engine settings từ một <see cref="SettingsDraft"/>.</summary>
public static class EngineSettingsSaver
{
    /// <summary>Ghi đủ probe/retry/backoff/watchdog/provider-quota settings.</summary>
    public static void Save(IAppSettingsService settings, SettingsDraft draft)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(draft);
        settings.Set(SettingsKeys.ProviderProbeTimeoutSec, draft.ProviderProbeTimeoutSec);
        settings.Set(SettingsKeys.TransientMaxRetries, draft.TransientMaxRetries);
        settings.Set(SettingsKeys.TransientBackoffBaseMs, draft.TransientBackoffBaseMs);
        settings.Set(SettingsKeys.UpstreamIdleTimeoutSec, draft.UpstreamIdleTimeoutSec);
        settings.Set(SettingsKeys.ProviderQuotaBlockSec, draft.ProviderQuotaBlockSec);
    }
}
