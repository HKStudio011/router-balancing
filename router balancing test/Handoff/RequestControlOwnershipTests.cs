using System.Net;
using System.Text;
using RouterBalancing.Contracts.Keeper.V1;
using router_balancing_test.Keeper;
using router_balancing_test.Processes;

namespace router_balancing_test.Handoff;

/// <summary>Kiểm tra request controls đi theo ownership, không theo dispatch owner tạm thờii.</summary>
public sealed class RequestControlOwnershipTests
{
    [Fact]
    public async Task HoldingCancel_RoutesToNewAndNeverDispatches()
    {
        var newUpstream = new GatedUpstream();
        await using var fixture = new HandoffProcessFixture(new GatedUpstream(), newUpstream);
        await fixture.StartAsync();
        await fixture.Coordinator.CutoverAsync();
        var response = await fixture.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post,
            "/v1/chat/completions") { Content = ChatBody("cancel-me") },
            HttpCompletionOption.ResponseHeadersRead);
        var requestId = response.Headers.GetValues("X-Request-Id").Single();

        var cancel = await fixture.Client.PostAsync($"/v1/requests/{requestId}/cancel", null);
        var body = await response.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        Assert.Contains("cancelled", body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, newUpstream.Calls);
    }

    [Fact]
    public async Task HoldingPriorityChange_BeforeActivationControlsFinalDispatchOrder()
    {
        var observation = new SharedUpstreamObservation();
        var newUpstream = new GatedUpstream(observation, "new");
        await using var fixture = new HandoffProcessFixture(new GatedUpstream(), newUpstream);
        await fixture.StartAsync();
        await fixture.Coordinator.CutoverAsync();
        var first = await fixture.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post,
            "/v1/chat/completions") { Content = ChatBody("first-normal") },
            HttpCompletionOption.ResponseHeadersRead);
        var second = await fixture.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post,
            "/v1/chat/completions") { Content = ChatBody("second-promoted") },
            HttpCompletionOption.ResponseHeadersRead);
        var secondId = second.Headers.GetValues("X-Request-Id").Single();

        var update = await fixture.Client.PostAsync($"/v1/requests/{secondId}/priority",
            new StringContent("{\"priority\":\"max\"}", Encoding.UTF8, "application/json"));
        await ActivateWhenReadyAsync(fixture);
        newUpstream.Release();
        await first.Content.ReadAsStringAsync();
        await second.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Equal(2, newUpstream.Calls);
        Assert.Contains("second-promoted", observation.Entries[0].Body);
        Assert.Contains("first-normal", observation.Entries[1].Body);
    }

    [Fact]
    public async Task StaleGenerationControl_IsRejectedWithoutMutatingPriority()
    {
        await using var fixture = new HandoffProcessFixture(new GatedUpstream(), new GatedUpstream());
        await fixture.StartAsync();
        await fixture.Coordinator.CutoverAsync();
        var response = await fixture.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post,
            "/v1/chat/completions") { Content = ChatBody("stale-control") },
            HttpCompletionOption.ResponseHeadersRead);
        var requestId = response.Headers.GetValues("X-Request-Id").Single();

        var stale = await fixture.Registry.Get(fixture.NewGenerationId).Requests.SetPriorityAsync(
            new SetPriorityRequest
            {
                RequestId = requestId,
                GenerationId = fixture.OldGenerationId.ToString(),
                OwnershipRevision = 0,
                Priority = RequestPriority.Highest,
            });
        var queued = await fixture.Registry.Get(fixture.NewGenerationId).Control.GetQueuedAsync(
            new QueuedLookup { RequestId = requestId });

        Assert.Equal(SetPriorityResponse.Types.Result.StaleOwner, stale.Result);
        Assert.Equal(RequestPriority.Normal, queued.Priority);
        response.Dispose();
    }

    [Fact]
    public async Task HoldingControls_WithoutPublicCredentials_Return401WithoutMutation()
    {
        var newUpstream = new GatedUpstream();
        await using var fixture = new HandoffProcessFixture(new GatedUpstream(), newUpstream);
        await fixture.StartAsync();
        var plaintext = await fixture.CreateClientKeyAsync();
        await fixture.Coordinator.CutoverAsync();
        var response = await fixture.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post,
            "/v1/chat/completions")
        {
            Content = ChatBody("secured-control"),
            Headers = { { "X-Api-Key", plaintext } },
        }, HttpCompletionOption.ResponseHeadersRead);
        var requestId = response.Headers.GetValues("X-Request-Id").Single();

        var cancel = await fixture.Client.PostAsync($"/v1/requests/{requestId}/cancel", null);
        var priority = await fixture.Client.PostAsync($"/v1/requests/{requestId}/priority",
            new StringContent("{\"priority\":\"max\"}", Encoding.UTF8, "application/json"));
        var authorizedCancel = await fixture.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post,
            $"/v1/requests/{requestId}/cancel") { Headers = { { "X-Api-Key", plaintext } } });
        var body = await response.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(HttpStatusCode.Unauthorized, cancel.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, priority.StatusCode);
        Assert.Equal(HttpStatusCode.OK, authorizedCancel.StatusCode);
        Assert.Contains("cancelled", body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, newUpstream.Calls);
        response.Dispose();
    }

    [Fact]
    public async Task PublicAbort_ActiveRequest_CancelsUpstream()
    {
        var upstream = new GatedUpstream();
        await using var fixture = new HandoffProcessFixture(upstream, new GatedUpstream());
        await fixture.StartAsync();
        var response = await fixture.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post,
            "/v1/chat/completions") { Content = ChatBody("active-abort") },
            HttpCompletionOption.ResponseHeadersRead);
        await upstream.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        response.Dispose();

        await upstream.Cancelled.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, upstream.Calls);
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
            catch (InvalidOperationException)
            {
                await Task.Delay(50);
            }
        }
        throw new TimeoutException("Old generation did not seal.");
    }

    private static StringContent ChatBody(string marker) => new(
        $"{{\"model\":\"m1\",\"messages\":[{{\"role\":\"user\",\"content\":\"{marker}\"}}],\"stream\":true}}",
        Encoding.UTF8, "application/json");
}
