using RouterBalancing.Core.Tools;

namespace router_balancing_test.Tools;

public sealed class LatestOnlyRunnerTests
{
    [Fact]
    public async Task RunAsync_SlowFirstFastSecond_OnlyLatestMayCommit()
    {
        using var runner = new LatestOnlyRunner();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = runner.RunAsync(async ct =>
        {
            firstStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return "old";
        });
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = await runner.RunAsync(_ => Task.FromResult("new"));
        var firstOutcome = await first;

        Assert.True(second.IsLatest);
        Assert.Equal("new", second.Value);
        Assert.False(firstOutcome.IsLatest);
    }

    [Fact]
    public async Task RunAsync_StaleFailure_IsSuppressedWithoutAffectingLatest()
    {
        using var runner = new LatestOnlyRunner();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = runner.RunAsync<string>(async _ =>
        {
            firstStarted.TrySetResult();
            await failFirst.Task;
            throw new InvalidOperationException("stale failure");
        });
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = await runner.RunAsync(_ => Task.FromResult("new"));
        failFirst.TrySetResult();
        var firstOutcome = await first;

        Assert.True(second.IsLatest);
        Assert.Equal("new", second.Value);
        Assert.False(firstOutcome.IsLatest);
    }

    [Fact]
    public async Task Dispose_CancelsInflightAndRejectsNewRuns()
    {
        var runner = new LatestOnlyRunner();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = runner.RunAsync(async ct =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return "old";
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        runner.Dispose();
        var outcome = await running;
        var invoked = false;
        var afterDispose = await runner.RunAsync(_ =>
        {
            invoked = true;
            return Task.FromResult("new");
        });

        Assert.False(outcome.IsLatest);
        Assert.False(afterDispose.IsLatest);
        Assert.False(invoked);
    }
}
