using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Engine;
using RouterBalancing.Keeper.Generations;
using RouterBalancing.SocketOwner.Handoff;
using CoreEngine = RouterBalancing.Core.Engine;

namespace router_balancing_test.Handoff;

/// <summary>Kiểm tra quiescence thực tế của old generation trước activation.</summary>
public sealed class GenerationSealTests
{
    [Fact]
    public async Task Seal_ExecutionZeroButResponseUnsettled_DoesNotSealUntilFinalized()
    {
        using var db = new TestDb();
        var executions = new ExecutionList(db.CreateFactory());
        var tracker = new ResponseFinalizationTracker();
        tracker.Increment();
        var lifecycle = new KeeperLifecycle(new RequestQueue(), executions, tracker);
        await lifecycle.CloseIngress(Command());

        var notReady = await lifecycle.TrySeal(Command());

        Assert.False(notReady.Sealed);
        Assert.Equal(GenerationStatus.Types.State.DrainingIngress, lifecycle.State);

        tracker.Decrement();
        var ready = await lifecycle.TrySeal(Command());
        Assert.True(ready.Sealed);
        Assert.Equal(GenerationStatus.Types.State.Sealed, lifecycle.State);
        Assert.Equal("handoff-1", ready.Certificate.HandoffId);
        Assert.Equal(7UL, ready.Certificate.HandoffEpoch);
        Assert.Equal(1UL, ready.Certificate.CertificateRevision);
    }

    [Fact]
    public async Task Seal_QueuedWork_PreventsQuiescence()
    {
        using var db = new TestDb();
        var queue = new RequestQueue();
        queue.Enqueue(new ProxyRequest("queued", CoreEngine.RequestPriority.Normal, "m", [1],
            new Microsoft.AspNetCore.Http.DefaultHttpContext()));
        var lifecycle = new KeeperLifecycle(queue, new ExecutionList(db.CreateFactory()),
            new ResponseFinalizationTracker());
        await lifecycle.CloseIngress(Command());

        var result = await lifecycle.TrySeal(Command());

        Assert.False(result.Sealed);
        Assert.Equal(GenerationStatus.Types.State.DrainingIngress, lifecycle.State);
    }

    [Fact]
    public async Task MissingActivationAck_ReconcilesForwardFromCommittedJournal()
    {
        var oldUpstream = new router_balancing_test.Keeper.GatedUpstream();
        var newUpstream = new router_balancing_test.Keeper.GatedUpstream();
        await using var fixture = new router_balancing_test.Processes.HandoffProcessFixture(
            oldUpstream, newUpstream, failNewActivationAck: true);
        await fixture.StartAsync();
        await fixture.Coordinator.CutoverAsync();

        await fixture.Coordinator.ActivateAsync();

        Assert.Equal(HandoffLifecycleState.Committed, fixture.Coordinator.Current!.State);
        Assert.Equal(fixture.NewGenerationId, fixture.Registry.Current.Id);
        var status = await fixture.Registry.Current.Control.GetStatusAsync(new StatusRequest
        {
            GenerationId = fixture.NewGenerationId.ToString(),
        });
        Assert.True(status.DispatchAllowed);
        Assert.Contains("Committed", await File.ReadAllTextAsync(fixture.HandoffJournalPath));
    }

    [Fact]
    public async Task Activation_WaitsForPublicAdmissionLeaseBeforeCommit()
    {
        await using var fixture = new router_balancing_test.Processes.HandoffProcessFixture(
            new router_balancing_test.Keeper.GatedUpstream(), new router_balancing_test.Keeper.GatedUpstream());
        await fixture.StartAsync();
        var publicWriter = fixture.Registry.Admit(1);
        publicWriter.MarkSubmissionCompleted();
        await fixture.Coordinator.CutoverAsync();

        var activation = fixture.Coordinator.ActivateAsync();
        await Task.Delay(150);
        var blockedBeforeDispose = !activation.IsCompleted;
        publicWriter.Dispose();
        await activation.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.True(blockedBeforeDispose);
        Assert.Equal(HandoffLifecycleState.Committed, fixture.Coordinator.Current!.State);
    }

    private static HandoffCommand Command() => new()
    {
        HandoffId = "handoff-1",
        HandoffEpoch = 7,
        GenerationId = "old-generation",
        CommandRevision = 1,
    };
}
