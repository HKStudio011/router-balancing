using System.Net;
using System.Text;
using router_balancing_test.Keeper;

namespace router_balancing_test.Processes;

/// <summary>Real process continuity cho old/new generation qua cùng public connections.</summary>
public sealed class HandoffContinuityTests
{
    [Fact]
    public async Task OldStreamingAndNonStreaming_FinishBeforeNewDispatch_OnSamePublicConnection()
    {
        var oldUpstream = new GatedUpstream();
        var newUpstream = new GatedUpstream();
        await using var fixture = new HandoffProcessFixture(oldUpstream, newUpstream);
        await fixture.StartAsync();

        var oldStream = fixture.StreamClient.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = ChatBody(true),
        }, HttpCompletionOption.ResponseHeadersRead);
        await oldUpstream.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        var oldPlain = fixture.Client.PostAsync("/v1/chat/completions", ChatBody(false));
        await WaitForOldPendingAsync(fixture);
        await fixture.Coordinator.CutoverAsync();
        Assert.Equal(0, newUpstream.Calls);
        oldUpstream.Release();
        var oldStreamResponse = await oldStream;
        var oldPlainCompleted = await Task.WhenAny(oldPlain, Task.Delay(5000));
        if (oldPlainCompleted != oldPlain)
        {
            var status = await fixture.Registry.Get(fixture.OldGenerationId).Control.GetStatusAsync(
                new RouterBalancing.Contracts.Keeper.V1.StatusRequest { GenerationId = fixture.OldGenerationId.ToString() });
            throw new TimeoutException($"oldPlain pending; upstreamCalls={oldUpstream.Calls}; status={status}");
        }
        var oldPlainResponse = await oldPlain;
        var newPlain = fixture.Client.PostAsync("/v1/chat/completions", ChatBody(false));
        var oldStreamBody = await oldStreamResponse.Content.ReadAsStringAsync();
        Assert.Contains("{\"x\":1}", oldStreamBody);
        Assert.Contains("[DONE]", oldStreamBody);
        oldStreamResponse.Dispose();
        var oldConnection = oldStreamResponse.Headers.GetValues("X-Connection-Id").Single();
        Assert.Equal(HttpStatusCode.OK, oldStreamResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, oldPlainResponse.StatusCode);

        await ActivateWhenReadyAsync(fixture);
        newUpstream.Release();
        var newResponse = await newPlain;
        Assert.Equal(HttpStatusCode.OK, newResponse.StatusCode);
        Assert.True(newUpstream.Calls >= 1);

        var afterTask = fixture.StreamClient.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = ChatBody(true),
        }, HttpCompletionOption.ResponseHeadersRead);
        var afterCompleted = await Task.WhenAny(afterTask, Task.Delay(5000));
        if (afterCompleted != afterTask)
        {
            var status = await fixture.Registry.Get(fixture.NewGenerationId).Control.GetStatusAsync(
                new RouterBalancing.Contracts.Keeper.V1.StatusRequest { GenerationId = fixture.NewGenerationId.ToString() });
            throw new TimeoutException($"after pending; newUpstreamCalls={newUpstream.Calls}; status={status}");
        }
        var after = await afterTask;
        Assert.Equal(oldConnection, after.Headers.GetValues("X-Connection-Id").Single());
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    private static async Task WaitForOldPendingAsync(HandoffProcessFixture fixture)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var status = await fixture.Registry.Get(fixture.OldGenerationId).Control.GetStatusAsync(
                new RouterBalancing.Contracts.Keeper.V1.StatusRequest
                {
                    GenerationId = fixture.OldGenerationId.ToString(),
                });
            if (status.PendingCount > 0) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Old non-stream request was not queued");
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
        throw new TimeoutException("Old generation did not seal");
    }

    private static StringContent ChatBody(bool stream) =>
        new($"{{\"model\":\"m1\",\"messages\":[{{\"role\":\"user\"}}],\"stream\":{stream.ToString().ToLowerInvariant()}}}",
            Encoding.UTF8, "application/json");
}
