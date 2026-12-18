using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Storage;

namespace router_balancing_test.Settings;

public sealed class EngineSettingsSaverTests
{
    [Fact]
    public void Save_PersistsAllEngineSettingsIncludingProviderQuotaBlockSec()
    {
        using var db = new TestDb();
        var factory = db.CreateFactory();
        DbInitializer.Initialize(factory);
        using var settings = new AppSettingsService(factory);
        var draft = new SettingsDraft
        {
            ProviderProbeTimeoutSec = 45,
            TransientMaxRetries = 7,
            TransientBackoffBaseMs = 1250,
            UpstreamIdleTimeoutSec = 30,
            ProviderQuotaBlockSec = 345,
        };

        EngineSettingsSaver.Save(settings, draft);

        Assert.Equal(45, settings.ProviderProbeTimeoutSec);
        Assert.Equal(7, settings.TransientMaxRetries);
        Assert.Equal(1250, settings.TransientBackoffBaseMs);
        Assert.Equal(30, settings.UpstreamIdleTimeoutSec);
        Assert.Equal(345, settings.ProviderQuotaBlockSec);
    }
}
