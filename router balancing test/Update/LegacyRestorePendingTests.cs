using RouterBalancing.LegacyMigrationBootstrap;

namespace router_balancing_test.Update;

public sealed class LegacyRestorePendingTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("rb-restore-pending-").FullName;

    [Fact]
    public async Task WaitForClear_BlocksSecondDecisionUntilWatcherCompletes()
    {
        await LegacyRestorePending.MarkAsync(_state, CancellationToken.None);
        var waiting = LegacyRestorePending.WaitForClearAsync(_state, TimeSpan.FromSeconds(5),
            CancellationToken.None);

        await Task.Delay(200);
        Assert.False(waiting.IsCompleted);
        LegacyRestorePending.Complete(_state);

        await waiting;
    }

    [Fact]
    public async Task AcquireAfterRestore_Pending_DoesNotHoldLockWhileWaiting()
    {
        await LegacyRestorePending.MarkAsync(_state, CancellationToken.None);
        var acquisition = LegacyRestorePending.AcquireAfterRestoreAsync(_state, TimeSpan.FromSeconds(5),
            CancellationToken.None);

        await Task.Delay(200);
        Assert.False(acquisition.IsCompleted);
        using (LegacyMigrationLock.Acquire(TimeSpan.FromMilliseconds(50))) { }
        LegacyRestorePending.Complete(_state);

        using var handle = await acquisition;
        Assert.NotNull(handle);
    }

    public void Dispose() => Directory.Delete(_state, recursive: true);
}
