using RouterBalancing.SocketOwner.Generations;

namespace router_balancing_test.SocketOwner;

/// <summary>Kiểm tra quiescence của GenerationDescriptor.</summary>
public sealed class GenerationDescriptorTests
{
    [Theory]
    [InlineData(0, 0, 0, 0, true)]
    [InlineData(1, 0, 0, 0, false)]
    [InlineData(0, 1, 0, 0, false)]
    [InlineData(0, 0, 1, 0, false)]
    [InlineData(0, 0, 0, 1, false)]
    public void IsQuiescent_RequiresEveryWorkCounterToBeZero(
        int pending, int inFlight, int unsettled, int scheduler, bool expected)
    {
        var generation = CreateGeneration();

        generation.UpdateCounts(pending, inFlight, unsettled, scheduler);

        Assert.Equal(expected, generation.IsQuiescent);
    }

    [Fact]
    public void NewGeneration_StartsWithoutIngressOrDispatchAuthority()
    {
        var generation = CreateGeneration();

        Assert.Equal(GenerationLifecycleState.Starting, generation.State);
        Assert.False(generation.ReadyForIngress);
        Assert.False(generation.DispatchAllowed);
    }

    private static GenerationDescriptor CreateGeneration() => new(
        generationId: Guid.NewGuid(),
        releaseId: "1.13.0_win-x64_test",
        protocolVersion: new Version(1, 0),
        processId: 123);
}
