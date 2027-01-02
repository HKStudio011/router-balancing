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

    [Fact]
    public async Task RunHandoff_StatusSamplingFails_EmitsHandoffStalledDiagnostic()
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
        try
        {
            // Chờ sample thành công đầu tiên (drain, inFlight=1) rồi mới bật lỗi GetStatus để
            // lastSuccessfulSample trong HandoffStalled mang giá trị thật, không phải null.
            var draining = await WaitForEventAsync(progress, "HandoffDrain", TestTimeouts.Rendezvous);
            Assert.Equal("draining", draining.Details!["phase"]?.GetValue<string>());
            fixture.FailOldKeeperStatus = true;

            // ≥10 sample lỗi liên tiếp → HandoffStalled; đây là diagnostic thuần quan sát.
            var stalled = await WaitForEventAsync(progress, "HandoffStalled", TimeSpan.FromSeconds(15));
            var details = stalled.Details!;
            Assert.True(details["consecutiveFailures"]!.GetValue<int>() >= 10,
                $"HandoffStalled phải chờ đủ ngưỡng lỗi liên tiếp: {details}.");
            Assert.Equal("draining", details["phase"]?.GetValue<string>());
            var lastSample = details["lastSuccessfulSample"];
            Assert.NotNull(lastSample);
            Assert.Equal(1, lastSample!["inFlight"]!.GetValue<int>());
            Assert.True(details["elapsedSinceFirstFailureMs"]!.GetValue<long>() >= 0);

            // NO behavior change: event không cancel/rollback — handoff vẫn commit khi drain hết.
            fixture.FailOldKeeperStatus = false;
            oldUpstream.Release();
            await run.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(HandoffLifecycleState.Committed, fixture.Coordinator.Current!.State);
            await response.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            fixture.FailOldKeeperStatus = false;
            oldUpstream.Release();
            await ObserveAsync(run);
            await ObserveAsync(response);
        }
    }

    [Fact]
    public async Task RunHandoff_CountdownContinuesWhenSamplingFailsPostDrain()
    {
        await using var fixture = new router_balancing_test.Processes.HandoffProcessFixture(
            new GatedUpstream(), new GatedUpstream(), refuseOldSeal: true);
        await fixture.StartAsync();
        using var processes = new GenerationProcessRegistry();
        var progress = new UpdateProgressReporter();
        var updates = new GenerationUpdateService(fixture.Registry, fixture.Coordinator, processes,
            progress: progress, handoffTimeout: Countdown);
        var run = RunHandoffAsync(updates, fixture);
        try
        {
            // Không request: sample đầu đã rỗng → post-drain countdown bắt đầu (seal bị residue giữ).
            var countdown = await WaitForEventAsync(progress, "HandoffDrain", TestTimeouts.Rendezvous);
            Assert.Equal("postDrainCountdown", countdown.Details!["phase"]?.GetValue<string>());

            // Bật lỗi GetStatus: đồng hồ ĐANG chạy phải tiếp tục tick — chỉ sample thành công cho
            // thấy visible work mới reset được đồng hồ, RPC lỗi không được đóng băng thời gian.
            fixture.FailOldKeeperStatus = true;
            var started = DateTimeOffset.UtcNow;
            await Assert.ThrowsAsync<InvalidOperationException>(() => run);
            var elapsed = DateTimeOffset.UtcNow - started;

            // Countdown fire → cancel → rollback; GetStatus old cũng lỗi nên rollback fail →
            // RecoveryRequired. Nếu lỗi sample đóng băng đồng hồ, seal loop retry vô hạn và test
            // này sẽ không kết thúc trong margin.
            Assert.Equal(HandoffLifecycleState.RecoveryRequired, fixture.Coordinator.Current!.State);
            Assert.True(elapsed < TimeSpan.FromSeconds(10),
                $"Countdown phải tiếp tục chạy khi sample lỗi, fire trong margin: {elapsed}.");
        }
        finally
        {
            fixture.FailOldKeeperStatus = false;
            await ObserveAsync(run);
        }
    }

    private static async Task<UpdateProgressEntry> WaitForEventAsync(UpdateProgressReporter progress,
        string phase, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var match = progress.Events.FirstOrDefault(entry => entry.Phase == phase);
            if (match is not null) return match;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Event '{phase}' không được phát trong {timeout}.");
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
