using RouterBalancing.SocketOwner.Handoff;
using router_balancing_test.Keeper;

namespace router_balancing_test.Handoff;

/// <summary>
/// F3: GetObservabilityAsync phải có deadline 5s/lần Keeper — một Keeper kẹt không được treo
/// poll observability của updater vô hạn; fallback về status cache gần nhất thành công, chưa có
/// cache thì để exception propagate (không tổng hợp state giả).
/// </summary>
public sealed class HandoffObservabilityDeadlineTests
{
    [Fact]
    public async Task GetObservability_KeeperStatusHang_ReturnsCachedStatusWithinDeadline()
    {
        await using var fixture = new router_balancing_test.Processes.HandoffProcessFixture(
            new GatedUpstream(), new GatedUpstream());
        await fixture.StartAsync();
        var first = await fixture.Coordinator.GetObservabilityAsync().WaitAsync(TestTimeouts.Rendezvous);
        fixture.HangNewKeeperStatus = true;
        var started = DateTimeOffset.UtcNow;

        var second = await fixture.Coordinator.GetObservabilityAsync().WaitAsync(TimeSpan.FromSeconds(8));

        var elapsed = DateTimeOffset.UtcNow - started;
        Assert.True(elapsed < TimeSpan.FromSeconds(7.5),
            $"Observability phải trả về trong deadline 5s thay vì treo vô hạn: {elapsed}.");
        Assert.Equal(first.New.State, second.New.State);
        Assert.Equal(first.New.InFlightCount, second.New.InFlightCount);
        Assert.Equal(first.Old.InFlightCount, second.Old.InFlightCount);
    }

    [Fact]
    public async Task GetObservability_KeeperStatusHangWithoutCache_PropagatesWithinDeadline()
    {
        await using var fixture = new router_balancing_test.Processes.HandoffProcessFixture(
            new GatedUpstream(), new GatedUpstream(), hangNewKeeperStatus: true);
        await fixture.StartAsync();
        var started = DateTimeOffset.UtcNow;

        await Assert.ThrowsAsync<TimeoutException>(() =>
            fixture.Coordinator.GetObservabilityAsync().WaitAsync(TimeSpan.FromSeconds(8)));

        // Phải nổ trong ~5s deadline của coordinator chứ không chờ hết budget của test.
        var elapsed = DateTimeOffset.UtcNow - started;
        Assert.True(elapsed < TimeSpan.FromSeconds(7.5), $"Propagate quá chậm: {elapsed}.");
        // Không được tổng hợp state giả: session giữ nguyên trạng thái chuẩn bị.
        Assert.Equal(HandoffLifecycleState.Ready, fixture.Coordinator.Current!.State);
    }
}
