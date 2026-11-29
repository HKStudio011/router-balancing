using System.Net;
using System.Text;
using Grpc.Core;
using RouterBalancing.SocketOwner.Handoff;
using router_balancing_test.Keeper;
using router_balancing_test.Processes;

namespace router_balancing_test.SocketOwner;

/// <summary>Kiểm tra giới hạn hữu hạn của Holding queue.</summary>
public sealed class HoldingCapacityTests
{
    [Fact]
    public void RequestCountLimit_Rejects257thRequest()
    {
        var limiter = new HoldingCapacityLimiter();
        for (var i = 0; i < HoldingCapacityLimiter.MaxRequests; i++) limiter.TryAcquire(1);

        var error = Assert.Throws<RpcException>(() => { limiter.TryAcquire(1); });
        Assert.Equal(StatusCode.ResourceExhausted, error.StatusCode);
    }

    [Fact]
    public void BufferedByteLimit_RejectsBeforeAcceptingMoreData()
    {
        var limiter = new HoldingCapacityLimiter();
        for (var acquired = 0L; acquired < HoldingCapacityLimiter.MaxBufferedBytes;
             acquired += HoldingCapacityLimiter.MaxMessageBytes)
        {
            limiter.TryAcquire(HoldingCapacityLimiter.MaxMessageBytes);
        }

        var error = Assert.Throws<RpcException>(() => { limiter.TryAcquire(1); });
        Assert.Equal(StatusCode.ResourceExhausted, error.StatusCode);
    }

    [Fact]
    public async Task PublicAdmission_WhenHoldingFull_ReturnsRetryableWithoutDispatch()
    {
        var oldUpstream = new GatedUpstream();
        var newUpstream = new GatedUpstream();
        await using var fixture = new HandoffProcessFixture(oldUpstream, newUpstream,
            holdingRequestLimit: 2);
        await fixture.StartAsync();
        await fixture.Coordinator.CutoverAsync();
        var first = await fixture.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = ChatBody(),
        }, HttpCompletionOption.ResponseHeadersRead);
        var second = await fixture.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = ChatBody(),
        }, HttpCompletionOption.ResponseHeadersRead);

        var rejected = await fixture.Client.PostAsync("/v1/chat/completions", ChatBody());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
        Assert.True(rejected.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Equal(0, newUpstream.Calls);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        first.Dispose();
        second.Dispose();
    }

    [Fact]
    public void Release_RestoresCapacityWithoutGoingNegative()
    {
        var limiter = new HoldingCapacityLimiter();
        limiter.TryAcquire(100);

        limiter.Release(100);

        Assert.Equal(0, limiter.RequestCount);
        Assert.Equal(0, limiter.BufferedBytes);
        Assert.Throws<InvalidOperationException>(() => { limiter.Release(1); });
    }

    private static StringContent ChatBody() =>
        new("{\"model\":\"m1\",\"messages\":[{\"role\":\"user\"}],\"stream\":true}",
            Encoding.UTF8, "application/json");
}
