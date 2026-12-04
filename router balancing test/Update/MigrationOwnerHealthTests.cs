using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Updater;

namespace router_balancing_test.Update;

public sealed class MigrationOwnerHealthTests
{
    [Fact]
    public async Task WaitAsync_ExpectedReleaseAndDispatchAllowed_Returns()
    {
        var status = await MigrationOwnerHealth.WaitAsync(() => false,
            () => Task.FromResult(new GenerationStatus { ReleaseId = "1.13.0-legacy", DispatchAllowed = true }),
            "1.13.0-legacy", TimeSpan.FromMilliseconds(100));

        Assert.Equal("1.13.0-legacy", status.ReleaseId);
    }

    [Fact]
    public async Task WaitAsync_StaleRelease_IsRejected()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => MigrationOwnerHealth.WaitAsync(() => false,
            () => Task.FromResult(new GenerationStatus { ReleaseId = "other", DispatchAllowed = true }),
            "1.13.0-legacy", TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public async Task WaitAsync_OwnerAlreadyExited_DoesNotTrustStatus()
    {
        var calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => MigrationOwnerHealth.WaitAsync(() => true,
            () =>
            {
                calls++;
                return Task.FromResult(new GenerationStatus { ReleaseId = "1.13.0-legacy", DispatchAllowed = true });
            },
            "1.13.0-legacy", TimeSpan.FromMilliseconds(100)));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task WaitAsync_TransientFailureThenExpectedRelease_Returns()
    {
        var calls = 0;
        var status = await MigrationOwnerHealth.WaitAsync(() => false,
            () =>
            {
                calls++;
                return calls == 1
                    ? throw new InvalidDataException("Role is not ready")
                    : Task.FromResult(new GenerationStatus { ReleaseId = "1.13.0-legacy", DispatchAllowed = true });
            },
            "1.13.0-legacy", TimeSpan.FromSeconds(1));

        Assert.True(status.DispatchAllowed);
        Assert.Equal(2, calls);
    }
}
