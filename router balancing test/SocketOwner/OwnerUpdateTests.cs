using Grpc.Core;
using RouterBalancing.SocketOwner.ControlPlane;

namespace router_balancing_test.SocketOwner;

public sealed class OwnerUpdateTests
{
    [Fact]
    public async Task PrepareOwnerUpdateAsync_PausesIngressAndReturnsReconnectMetadata()
    {
        await using var fixture = new Processes.HandoffProcessFixture(
            new Keeper.GatedUpstream(), new Keeper.GatedUpstream());
        await fixture.StartAsync();
        var control = new OwnerControlService(fixture.Registry);

        var reconnect = await control.PrepareOwnerUpdateAsync(CancellationToken.None);

        Assert.Equal(fixture.OldGenerationId, reconnect.GenerationId);
        Assert.Equal(fixture.OldPipe, reconnect.PipeName);
        Assert.NotNull(reconnect.Capability);
        Assert.Throws<RpcException>(() => fixture.Registry.Admit(0));

        await control.ResumeOwnerUpdateAsync();
        using var admission = fixture.Registry.Admit(0);
        Assert.Equal(fixture.OldGenerationId, admission.Generation.Id);
    }

    [Fact]
    public async Task PrepareOwnerUpdateAsync_WaitsForPublicWriterLease()
    {
        await using var fixture = new Processes.HandoffProcessFixture(
            new Keeper.GatedUpstream(), new Keeper.GatedUpstream());
        await fixture.StartAsync();
        var control = new OwnerControlService(fixture.Registry);
        using var admission = fixture.Registry.Admit(0);

        var prepare = control.PrepareOwnerUpdateAsync(CancellationToken.None);
        await Task.Delay(50);

        Assert.False(prepare.IsCompleted);
        admission.Dispose();
        await prepare.WaitAsync(TimeSpan.FromSeconds(2));
    }
}
