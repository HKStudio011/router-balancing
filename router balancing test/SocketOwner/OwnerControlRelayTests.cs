using System.Text;
using RouterBalancing.Keeper.Generations;
using RouterBalancing.SocketOwner.ControlPlane;
using router_balancing_test.Keeper;
using router_balancing_test.Processes;

namespace router_balancing_test.SocketOwner;

/// <summary>Kiểm tra Owner aggregate queue/status và relay events/config giữa hai Keepers.</summary>
public sealed class OwnerControlRelayTests
{
    [Fact]
    public async Task QueueAndInFlight_AreAggregatedAcrossOldAndNew()
    {
        var oldUpstream = new GatedUpstream();
        await using var fixture = new HandoffProcessFixture(oldUpstream, new GatedUpstream());
        await fixture.StartAsync();
        var oldActive = await fixture.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post,
            "/v1/chat/completions") { Content = ChatBody("old-active") }, HttpCompletionOption.ResponseHeadersRead);
        await oldUpstream.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        var oldQueued = await fixture.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post,
            "/v1/chat/completions") { Content = ChatBody("old-queued") }, HttpCompletionOption.ResponseHeadersRead);
        await fixture.Coordinator.CutoverAsync();
        var newQueued = await fixture.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post,
            "/v1/chat/completions") { Content = ChatBody("new-queued") }, HttpCompletionOption.ResponseHeadersRead);
        var control = new OwnerControlService(fixture.Registry, fixture.Coordinator);

        var status = await control.GetStatusAsync();
        var queued = await control.ListQueuedAsync();

        Assert.Equal(1, status.InFlightCount);
        Assert.Equal(2, queued.Requests.Count);
        Assert.Contains(queued.Requests, request => request.Id == oldQueued.Headers.GetValues("X-Request-Id").Single());
        Assert.Contains(queued.Requests, request => request.Id == newQueued.Headers.GetValues("X-Request-Id").Single());
        oldUpstream.Release();
        await oldActive.Content.ReadAsStringAsync();
        await oldQueued.Content.ReadAsStringAsync();
        newQueued.Dispose();
    }

    [Fact]
    public async Task InvalidationAndEventRelay_IncludeBothGenerationIdentities()
    {
        await using var fixture = new HandoffProcessFixture(new GatedUpstream(), new GatedUpstream());
        await fixture.StartAsync();
        var control = new OwnerControlService(fixture.Registry, fixture.Coordinator);
        var areas = new[] { "trace", "monitor", "dataset", "log" };
        foreach (var area in areas)
        {
            fixture.EventBuses[fixture.OldPipe].Publish(area, ByteContent(area + "-old"));
            fixture.EventBuses[fixture.NewPipe].Publish(area, ByteContent(area + "-new"));
        }

        var acknowledged = await control.InvalidateConfigurationAsync(7, ["settings", "client_keys"]);
        var events = await control.WatchEventsAsync(0, areas);

        Assert.True(acknowledged);
        Assert.Equal(8, events.Count);
        Assert.Equal(areas.Order().ToArray(), events.Select(item => item.Area).Distinct().Order().ToArray());
        var expectedGenerations = new[] { fixture.OldGenerationId.ToString(), fixture.NewGenerationId.ToString() }
            .Order().ToArray();
        Assert.Equal(expectedGenerations, events.Select(item => item.GenerationId).Distinct().Order().ToArray());
        Assert.All(events, item => Assert.DoesNotContain("secret", item.Payload.ToStringUtf8()));
    }

    private static Google.Protobuf.ByteString ByteContent(string value) =>
        Google.Protobuf.ByteString.CopyFrom(value, Encoding.UTF8);

    private static StringContent ChatBody(string marker) => new(
        $"{{\"model\":\"m1\",\"messages\":[{{\"role\":\"user\",\"content\":\"{marker}\"}}],\"stream\":true}}",
        Encoding.UTF8, "application/json");
}
