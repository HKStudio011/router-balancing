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
