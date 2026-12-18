using Grpc.Core;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Security;
using RouterBalancing.Keeper.Generations;

namespace router_balancing_test.SocketOwner;

/// <summary>Kiểm tra lifecycle standby và single-instance theo role.</summary>
[Collection("SingleInstance")]
public sealed class GenerationLifecycleTests
{
    [Fact]
    public void Standby_DoesNotAllowDispatchUntilActivate()
    {
        using var db = new TestDb();
        var lifecycle = new KeeperLifecycle(new RequestQueue(), new ExecutionList(db.CreateFactory()));

        lifecycle.StartStandby();
        Assert.False(lifecycle.DispatchAllowed);
        lifecycle.Activate();
        Assert.True(lifecycle.DispatchAllowed);
    }

    [Fact]
    public async Task SubsequentHandoff_WithHigherEpoch_IsAcceptedAfterReactivation()
    {
        using var db = new TestDb();
        var lifecycle = new KeeperLifecycle(new RequestQueue(), new ExecutionList(db.CreateFactory()));
        lifecycle.StartStandby();
        lifecycle.Activate();
        var first = new HandoffCommand
        {
            HandoffId = "first", HandoffEpoch = 1, GenerationId = "generation-a", CommandRevision = 1,
        };
        lifecycle.CloseIngress(first);
        lifecycle.Reactivate(first);
        var second = new HandoffCommand
        {
            HandoffId = "second", HandoffEpoch = 2, GenerationId = "generation-a", CommandRevision = 1,
        };

        var status = await lifecycle.CloseIngress(second);

        Assert.Equal(GenerationStatus.Types.State.DrainingIngress, status.State);
        var seal = await lifecycle.TrySeal(second);
        Assert.Equal(2UL, seal.Certificate.HandoffEpoch);
    }

    [Fact]
    public async Task NewerHandoff_WhenAlreadySealed_IsRejectedWithoutLosingCertificate()
    {
        using var db = new TestDb();
        var lifecycle = new KeeperLifecycle(new RequestQueue(), new ExecutionList(db.CreateFactory()));
        lifecycle.StartStandby();
        lifecycle.Activate();
        var first = new HandoffCommand
        {
            HandoffId = "first", HandoffEpoch = 1, GenerationId = "generation-a", CommandRevision = 1,
        };
        await lifecycle.CloseIngress(first);
        _ = await lifecycle.TrySeal(first);
        var second = new HandoffCommand
        {
            HandoffId = "second", HandoffEpoch = 2, GenerationId = "generation-a", CommandRevision = 1,
        };

        await Assert.ThrowsAsync<RpcException>(() => lifecycle.TrySeal(second));
        var current = await lifecycle.TrySeal(first);
        Assert.Equal(1UL, current.Certificate.HandoffEpoch);
    }

    [Fact]
    public void UiAndSocketOwner_CanCoexist_ButUiCannotDuplicate()
    {
        SingleInstanceGuard.Release();
        try
        {
            Assert.True(SingleInstanceGuard.TryAcquire(AgentRole.Ui));
            Assert.True(SingleInstanceGuard.TryAcquire(AgentRole.SocketOwner));
            Assert.False(SingleInstanceGuard.TryAcquire(AgentRole.Ui));
        }
        finally
        {
            SingleInstanceGuard.Release();
        }
    }
}
