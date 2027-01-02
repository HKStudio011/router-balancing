using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.Core.Update;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.Handoff;
using router_balancing_test.Keeper;

namespace router_balancing_test.Handoff;

/// <summary>
/// Post-drain countdown watchdog cho Keeper handoff: đồng hồ CHỈ chạy khi queue + executions
/// của old đã rỗng (residue finalization/submissions giữ seal mở); drain còn visible work chờ
/// vô hạn theo spec 001 — stream dài với counter ổn định không được rollback.
/// </summary>
public sealed class HandoffCountdownWatchdogTests
{
    private static readonly TimeSpan Countdown = TimeSpan.FromMilliseconds(1500);

    [Fact]
    public async Task RunHandoff_LongDrainWithVisibleWork_NoCountdown_Commits()
    {
        var oldUpstream = new GatedUpstream();
        await using var fixture = new router_balancing_test.Processes.HandoffProcessFixture(
            oldUpstream, new GatedUpstream());
        await fixture.StartAsync();
        using var processes = new GenerationProcessRegistry();
        var progress = new UpdateProgressReporter();
        var updates = new GenerationUpdateService(fixture.Registry, fixture.Coordinator, processes,
            progress: progress, handoffTimeout: Countdown);
        var clientKey = await fixture.CreateClientKeyAsync();
        var response = SendChatAsync(fixture.Client, clientKey);
        var second = SendChatAsync(fixture.Client, clientKey);
        await oldUpstream.Entered.WaitAsync(TestTimeouts.Rendezvous);
        var run = RunHandoffAsync(updates, fixture);
        var started = DateTimeOffset.UtcNow;
        try
        {
            // 2 requests với MaxConcurrent=1: một executions + một queue — visible work suốt
            // drain, kéo dài lâu hơn countdown (1.5s) để fixed-cap cũ cắt ngang và fail.
            await Task.Delay(2500);
            oldUpstream.Release();
            await run.WaitAsync(TimeSpan.FromSeconds(30));
            var elapsed = DateTimeOffset.UtcNow - started;

            Assert.Equal(HandoffLifecycleState.Committed, fixture.Coordinator.Current!.State);
            Assert.True(elapsed > Countdown, $"Drain phải vượt cửa sổ countdown mà vẫn commit: {elapsed}.");
            Assert.Contains(progress.Events, entry => entry.Phase == "HandoffDrain");
            await Task.WhenAll(response, second).WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            oldUpstream.Release();
            await ObserveAsync(run);
            await ObserveAsync(response, second);
        }
    }

    [Fact]
    public async Task RunHandoff_StableCounterLongStream_DoesNotRollback()
    {
        var oldUpstream = new GatedUpstream();
        await using var fixture = new router_balancing_test.Processes.HandoffProcessFixture(
            oldUpstream, new GatedUpstream());
        await fixture.StartAsync();
        using var processes = new GenerationProcessRegistry();
        var progress = new UpdateProgressReporter();
        var updates = new GenerationUpdateService(fixture.Registry, fixture.Coordinator, processes,
            progress: progress, handoffTimeout: Countdown);
        var clientKey = await fixture.CreateClientKeyAsync();
        var response = SendChatAsync(fixture.Client, clientKey);
        await oldUpstream.Entered.WaitAsync(TestTimeouts.Rendezvous);
        var run = RunHandoffAsync(updates, fixture);
        var started = DateTimeOffset.UtcNow;
        try
        {
            // Stream dài: InFlight=1 ổn định (counter KHÔNG đổi) lâu hơn countdown — đồng hồ
            // post-drain không được chạy khi còn executions; thiết kế reset-theo-counter-change
            // sẽ giết stream hợp lệ này.
            await Task.Delay(4000);
            Assert.Equal(HandoffLifecycleState.DrainingOld, fixture.Coordinator.Current!.State);
            Assert.DoesNotContain("Rollback", progress.Events.Select(entry => entry.Phase));

            oldUpstream.Release();
            await run.WaitAsync(TimeSpan.FromSeconds(30));
            var elapsed = DateTimeOffset.UtcNow - started;

            Assert.Equal(HandoffLifecycleState.Committed, fixture.Coordinator.Current!.State);
            Assert.True(elapsed > Countdown, $"Drain phải vượt cửa sổ countdown mà vẫn commit: {elapsed}.");
            Assert.Contains(progress.Events, entry => entry.Phase == "HandoffDrain");
            await response.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            oldUpstream.Release();
            await ObserveAsync(run);
            await ObserveAsync(response);
        }
    }

    [Fact]
    public async Task RunHandoff_PostDrainResidue_Stuck_RollsBackAfterCountdown()
    {
        var oldUpstream = new GatedUpstream();
        await using var fixture = new router_balancing_test.Processes.HandoffProcessFixture(
            oldUpstream, new GatedUpstream(), refuseOldSeal: true);
        await fixture.StartAsync();
        using var processes = new GenerationProcessRegistry();
        var progress = new UpdateProgressReporter();
        var updates = new GenerationUpdateService(fixture.Registry, fixture.Coordinator, processes,
            progress: progress, handoffTimeout: Countdown);
        var clientKey = await fixture.CreateClientKeyAsync();
        var response = SendChatAsync(fixture.Client, clientKey);
        await oldUpstream.Entered.WaitAsync(TestTimeouts.Rendezvous);
        var run = RunHandoffAsync(updates, fixture);
        var started = DateTimeOffset.UtcNow;
        try
        {
            // Drain phase: visible work lâu hơn countdown — không đồng hồ, không rollback.
            await Task.Delay(2500);
            Assert.Equal(HandoffLifecycleState.DrainingOld, fixture.Coordinator.Current!.State);
            Assert.DoesNotContain("Rollback", progress.Events.Select(entry => entry.Phase));
            Assert.Contains(progress.Events, entry => entry.Phase == "HandoffDrain"
                && entry.Details!["phase"]?.GetValue<string>() == "draining");

            // Drain xong nhưng seal vẫn bị residue giữ mở → post-drain countdown phải fire.
            oldUpstream.Release();
            await run.WaitAsync(TimeSpan.FromSeconds(30));
            var elapsed = DateTimeOffset.UtcNow - started;

            Assert.Equal(HandoffLifecycleState.Aborted, fixture.Coordinator.Current!.State);
            Assert.Contains("Rollback", progress.Events.Select(entry => entry.Phase));
            // Rollback chỉ được xảy ra sau khi drain hết visible work (hold 2.5s) — countdown
            // không được tính trong drain phase.
            Assert.True(elapsed > TimeSpan.FromMilliseconds(2500),
                $"Rollback không được xảy ra trong drain phase: {elapsed}.");
            await response.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            oldUpstream.Release();
            await ObserveAsync(run);
            await ObserveAsync(response);
        }
    }

    private static Task RunHandoffAsync(GenerationUpdateService updates,
        router_balancing_test.Processes.HandoffProcessFixture fixture)
    {
        var handoff = fixture.Coordinator.Current!;
        return (Task)typeof(GenerationUpdateService).GetMethod("RunHandoffAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(updates,
            [fixture.OldGenerationId, fixture.NewGenerationId, handoff,
                new PrepareHandoffRequest(), CancellationToken.None])!;
    }

    private static Task<HttpResponseMessage> SendChatAsync(HttpClient client, string clientKey)
    {
        // Không dispose request: response còn pending sau khi SendAsync trả về.
        var content = new StringContent(
            "{\"model\":\"m1\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]}",
            Encoding.UTF8, "application/json");
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", clientKey);
        return client.SendAsync(request);
    }

    /// <summary>Teardown chỉ quan tâm handoff/response đã settle; lỗi tại đây không che lỗi thật.</summary>
    private static async Task ObserveAsync(params Task[] tasks)
    {
        try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (Exception) { /* teardown: assertion chính đã kể trước đó */ }
    }
}
