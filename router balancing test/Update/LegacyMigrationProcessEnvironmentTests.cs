using System.Diagnostics;
using RouterBalancing.Updater;

namespace router_balancing_test.Update;

public sealed class LegacyMigrationProcessEnvironmentTests
{
    [Fact]
    public void Configure_PersistentDataOverride_KeepsDatabaseSeparateFromRuntimeState()
    {
        var start = new ProcessStartInfo();

        LegacyMigrationProcessEnvironment.Configure(start, @"C:\runtime", @"C:\persistent");

        Assert.Equal(@"C:\persistent", start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"]);
        Assert.Equal(@"C:\runtime", start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"]);
    }

    [Fact]
    public void Configure_WithoutPersistentDataOverride_UsesLegacyStateForBoth()
    {
        var start = new ProcessStartInfo();

        LegacyMigrationProcessEnvironment.Configure(start, @"C:\legacy-state", null);

        Assert.Equal(@"C:\legacy-state", start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"]);
        Assert.Equal(@"C:\legacy-state", start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"]);
    }
}
