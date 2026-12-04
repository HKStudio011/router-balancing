using RouterBalancing.LegacyMigrationBootstrap;

namespace router_balancing_test.Update;

public sealed class LegacyMigrationLockTests
{
    [Fact]
    public async Task Acquire_SecondInstanceWaitsForRelease()
    {
        var name = "rb-test-migration-" + Guid.NewGuid().ToString("N");
        using (LegacyMigrationLock.Acquire(TimeSpan.FromSeconds(1), name))
        {
            await Assert.ThrowsAsync<TimeoutException>(() => Task.Run(() => LegacyMigrationLock.Acquire(
                TimeSpan.FromMilliseconds(50), name)));
        }

        using var second = LegacyMigrationLock.Acquire(TimeSpan.FromSeconds(1), name);
        Assert.NotNull(second);
    }
}
