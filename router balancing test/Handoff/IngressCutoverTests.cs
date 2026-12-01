using System.Text;
using router_balancing_test.Keeper;
using router_balancing_test.Processes;
using RouterBalancing.SocketOwner.ControlPlane;
using RouterBalancing.Contracts.Keeper.V1;

namespace router_balancing_test.Handoff;

/// <summary>Kiểm tra ingress ownership và old-first barrier.</summary>
public sealed class IngressCutoverTests
{
    [Fact]
    public async Task SecondHandoff_IsRejectedWhileFirstIsActive()
    {
        await using var fixture = new HandoffProcessFixture(new GatedUpstream(), new GatedUpstream());
        await fixture.StartAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.PrepareAsync(fixture.OldGenerationId, Guid.NewGuid(), Guid.NewGuid().ToString("N")));
        Assert.Contains("already", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NewHighestPriority_DoesNotBypassOldNormalRequest()
    {
        var oldUpstream = new GatedUpstream();
        var newUpstream = new GatedUpstream();
        await using var fixture = new HandoffProcessFixture(oldUpstream, newUpstream);
        await fixture.StartAsync();
        var oldStream = fixture.Client.PostAsync("/v1/chat/completions", ChatBody(true));
        await oldUpstream.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Coordinator.CutoverAsync();
        var newHighest = fixture.Client.PostAsync("/v1/chat/completions", ChatBody(true, priority: "max"));
        await Task.WhenAny(newUpstream.Entered, WaitForNewPendingAsync(fixture));

        Assert.Equal(0, newUpstream.Calls);
        var control = new OwnerControlService(fixture.Registry, fixture.Coordinator);
        var snapshot = await control.GetHandoffAsync();
        Assert.Equal(fixture.Coordinator.Current!.HandoffId, snapshot.HandoffId);
        Assert.Equal(fixture.OldGenerationId, snapshot.DispatchOwnerGenerationId);
        Assert.Equal(GenerationStatus.Types.State.DrainingIngress, snapshot.Old.State);
        Assert.Equal(GenerationStatus.Types.State.HoldingIngress, snapshot.New.State);
        Assert.Equal(1, snapshot.New.HoldingRequestCount);
        Assert.True(snapshot.New.HoldingBufferedBytes > 0);
        oldUpstream.Release();
        await oldStream;
        await ActivateWhenReadyAsync(fixture);
        newUpstream.Release();
        await newHighest;
        Assert.True(newUpstream.Calls >= 1);
    }

    private static async Task WaitForNewPendingAsync(HandoffProcessFixture fixture)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var status = await fixture.Registry.Get(fixture.NewGenerationId).Control.GetStatusAsync(
                new RouterBalancing.Contracts.Keeper.V1.StatusRequest
                {
                    GenerationId = fixture.NewGenerationId.ToString(),
                });
            if (status.PendingCount > 0) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("New request was not queued in Holding.");
    }

    private static async Task ActivateWhenReadyAsync(HandoffProcessFixture fixture)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            try
            {
                await fixture.Coordinator.ActivateAsync();
                return;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("quiescence", StringComparison.Ordinal))
            {
                await Task.Delay(50);
            }
        }
        throw new TimeoutException("Old generation did not become quiescent.");
    }

    private static StringContent ChatBody(bool stream, string? priority = null)
    {
        var content = new StringContent(
            $"{{\"model\":\"m1\",\"messages\":[{{\"role\":\"user\"}}],\"stream\":{stream.ToString().ToLowerInvariant()}}}",
            Encoding.UTF8, "application/json");
        if (priority is not null) content.Headers.Add("X-Priority", priority);
        return content;
    }
}
