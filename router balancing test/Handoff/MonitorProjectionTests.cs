using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Google.Protobuf;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Engine;
using RouterBalancing.Keeper.Generations;
using RouterBalancing.SocketOwner.ControlPlane;
using router_balancing.Services;
using router_balancing_test.Keeper;
using router_balancing_test.Update;
using router_balancing_test.Engine;
using RequestPriority = RouterBalancing.Contracts.Keeper.V1.RequestPriority;

namespace router_balancing_test.Handoff;

public sealed class MonitorProjectionTests
{
    [Fact]
    public async Task KeeperRequest_ProjectsPromptAndResponseIntoSeparateUiStore()
    {
        var upstream = new GatedUpstream(validChatResponse: true);
        await using var fixture = new Processes.HandoffProcessFixture(upstream, upstream);
        await fixture.StartOldOnlyAsync();
        var key = await fixture.CreateClientKeyAsync();
        upstream.Release();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent("""{"model":"m1","messages":[{"role":"user","content":"hello"}]}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await fixture.Client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var id = response.Headers.GetValues("X-Request-Id").Single();
        var backend = fixture.KeeperApp.Services.GetRequiredService<IApiMonitorStore>();

        await WaitUntilAsync(() => backend.Find(id)?.ResponseBody is { Length: > 0 });
        var bus = fixture.EventBuses.Values.Single();
        Assert.NotEmpty(bus.Snapshot(0, ["monitor"]));
        var log = new NullLog();
        var feed = new TraceFeed(log);
        var monitor = new ApiMonitorStore(feed, log, TimeProvider.System);
        var relay = new OwnerEventRelay(new BusOwner(bus), feed, log, monitor);
        relay.Start();
        await WaitUntilAsync(() => monitor.Find(id)?.PromptBody?.Contains("hello") == true);
        var projected = monitor.Find(id)!;
        Assert.Contains("hello", projected.PromptBody!);
        Assert.Equal(backend.Find(id)!.ResponseBody, projected.ResponseBody);
        Assert.Equal(backend.Find(id)!.PromptTokens, projected.PromptTokens);
    }

    [Fact]
    public void Replay_DoesNotDoubleCountTokens()
    {
        var store = new ApiMonitorStore(new TraceFeed(new NullLog()), new NullLog(), TimeProvider.System);
        var record = new ApiCallRecord("r", "m", DateTimeOffset.UtcNow, ApiCallState.Done,
            null, null, 200, true, null, 10, 5, null, null, null, null,
            "prompt", "response", null);
        store.ImportRemote(new MonitorSnapshot("generation-a", 1, record.StartedAt, record));
        store.ImportRemote(new MonitorSnapshot("generation-a", 1, record.StartedAt, record));
        Assert.Equal(15L, store.TodayTokens);
        Assert.Equal("prompt", store.Find("r")!.PromptBody);
    }

    [Fact]
    public void MonitorJournal_BoundedBytes_KeepsTraceAndOtherMonitorEvents()
    {
        var bus = new KeeperEventBus();
        Assert.True(bus.PublishMonitor(Google.Protobuf.ByteString.CopyFromUtf8(new string('x', 1024))));
        bus.Publish("trace", Google.Protobuf.ByteString.CopyFromUtf8("trace"));
        Assert.Equal(2, bus.Snapshot(0, ["monitor", "trace"]).Count);
        Assert.True(bus.PublishMonitor(Google.Protobuf.ByteString.CopyFromUtf8(new string('x', 4 * 1024 * 1024))));
        Assert.DoesNotContain(bus.Snapshot(0, ["monitor"]), e => e.Payload.Length == 1024);
        Assert.Single(bus.Snapshot(0, ["trace"]));
    }

    [Fact]
    public void MonitorJournal_InterleavedEvents_PreserveByteBudget()
    {
        var bus = new KeeperEventBus();
        for (var i = 0; i < 120; i++) Assert.True(bus.PublishMonitor(Google.Protobuf.ByteString.CopyFromUtf8(new string('x', 64 * 1024))));
        for (var i = 0; i < 12000; i++) bus.Publish("trace", Google.Protobuf.ByteString.CopyFromUtf8("x"));
        Assert.True(bus.PublishMonitor(Google.Protobuf.ByteString.CopyFromUtf8(new string('x', 64 * 1024))));
        var events = bus.Snapshot(0, ["monitor", "trace"]);
        Assert.Contains(events, e => e.Area == "monitor" && e.EventId > 120);
        var bytes = events.Where(e => e.Area == "monitor").Sum(e => e.Payload.Length);
        Assert.InRange(bytes, 0, 4 * 1024 * 1024);
    }

    [Fact]
    public void MonitorJournal_GenericPublishMonitorSharesByteBudget()
    {
        var bus = new KeeperEventBus();
        bus.Publish("monitor", Google.Protobuf.ByteString.CopyFromUtf8(new string('a', 3 * 1024 * 1024)));
        Assert.True(bus.PublishMonitor(Google.Protobuf.ByteString.CopyFromUtf8(new string('b', 2 * 1024 * 1024))));

        var bytes = bus.Snapshot(0, ["monitor"]).Sum(e => e.Payload.Length);
        Assert.InRange(bytes, 0, 4 * 1024 * 1024);
    }

    [Fact]
    public void MonitorJournal_ByteEvictedMonitorIsNotSubtractedAgainByEventCap()
    {
        var bus = new KeeperEventBus();
        Assert.True(bus.PublishMonitor(Google.Protobuf.ByteString.CopyFromUtf8(new string('a', 3 * 1024 * 1024))));
        for (var i = 0; i < 1023; i++) bus.Publish("trace", Google.Protobuf.ByteString.CopyFromUtf8("x"));
        Assert.True(bus.PublishMonitor(Google.Protobuf.ByteString.CopyFromUtf8(new string('b', 2 * 1024 * 1024))));
        Assert.True(bus.PublishMonitor(Google.Protobuf.ByteString.CopyFromUtf8(new string('c', 4 * 1024 * 1024))));

        var bytes = bus.Snapshot(0, ["monitor"]).Sum(e => e.Payload.Length);
        Assert.InRange(bytes, 0, 4 * 1024 * 1024);
    }

    [Fact]
    public void ImportRemote_OlderGenerationDoesNotReplaceNewerGeneration()
    {
        var store = new ApiMonitorStore(new TraceFeed(new NullLog()), new NullLog(), TimeProvider.System);
        var now = DateTimeOffset.UtcNow;
        var old = new ApiCallRecord("same-id", "m", now.AddDays(-1), ApiCallState.Done, null, null, 200, true, null, 10, 5, null, null, null, null, "old-body", null, null);
        var current = old with { StartedAt = now, PromptBody = "current-body", PromptTokens = 20, CompletionTokens = 5 };
        store.ImportRemote(new MonitorSnapshot("generation-b", 1, now, current));
        store.ImportRemote(new MonitorSnapshot("generation-a", 100, now.AddDays(-1), old));
        Assert.Equal("current-body", store.Find("same-id")!.PromptBody);
        Assert.Equal(25L, store.TodayTokens);
    }

    [Fact]
    public void ImportRemote_ReplayedYesterdayTokensStayOutOfToday()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var store = new ApiMonitorStore(new TraceFeed(new NullLog()), new NullLog(), clock);
        var yesterday = clock.GetUtcNow().AddDays(-1);
        var record = new ApiCallRecord("r", "m", yesterday, ApiCallState.Done, null, yesterday, 200, true, null, 10, 5, null, null, null, null, null, null, null);
        store.ImportRemote(new MonitorSnapshot("generation-a", 1, yesterday, record));
        Assert.Equal(0L, store.TodayTokens);
    }

    [Fact]
    public void ImportRemote_SwitchingGenerationDoesNotCarryPreviousGenerationTokens()
    {
        var store = new ApiMonitorStore(new TraceFeed(new NullLog()), new NullLog(), TimeProvider.System);
        var now = DateTimeOffset.UtcNow;
        var first = new ApiCallRecord("first", "m", now, ApiCallState.Done, null, now, 200, true, null, 10, 5, null, null, null, null, null, null, null);
        var second = new ApiCallRecord("second", "m", now.AddSeconds(1), ApiCallState.Done, null, now.AddSeconds(1), 200, true, null, 20, 5, null, null, null, null, null, null, null);

        store.ImportRemote(new MonitorSnapshot("generation-a", 1, now, first));
        store.ImportRemote(new MonitorSnapshot("generation-b", 1, now.AddSeconds(1), second));

        Assert.Equal(25L, store.TodayTokens);
        Assert.Null(store.Find("first"));
    }

    [Fact]
    public void ImportRemote_RecordUpdatedOnNewDayCountsFullTokensToday()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 10, 6, 12, 0, 0, TimeSpan.Zero));
        var store = new ApiMonitorStore(new TraceFeed(new NullLog()), new NullLog(), clock);
        var yesterday = clock.GetUtcNow().AddDays(-1);
        var record = new ApiCallRecord("r", "m", yesterday, ApiCallState.Done, null, yesterday, 200, true, null, 10, 5, null, null, null, null, null, null, null);
        store.ImportRemote(new MonitorSnapshot("generation-a", 1, yesterday, record));

        clock.AdvanceDays(1);
        var updated = record with { PromptTokens = 20, CompletionTokens = 5 };
        store.ImportRemote(new MonitorSnapshot("generation-a", 2, clock.GetUtcNow(), updated));

        Assert.Equal(25L, store.TodayTokens);
    }

    [Fact]
    public void ControlService_ForwardsMonitorSnapshots()
    {
        var bus = new KeeperEventBus();
        var log = new NullLog();
        var store = new ApiMonitorStore(new TraceFeed(log), log, TimeProvider.System);
        var control = new RouterBalancing.Keeper.Generations.KeeperControlService(
            null!, new KeeperLifecycle(null!, null!), null!, bus, null!, null!, null!, null!,
            new TraceFeed(log), log, null!, null, null, store);
        store.StartRequest("r1", "m1", System.Text.Encoding.UTF8.GetBytes("hello"));
        var snapshot = Assert.Single(bus.Snapshot(0, ["monitor"]));
        var envelope = System.Text.Json.JsonSerializer.Deserialize<MonitorSnapshot>(snapshot.Payload.ToByteArray())!;
        var record = envelope.Record;
        Assert.Equal("hello", record.PromptBody);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (timeout.IsCancellationRequested) throw new TimeoutException("Projection timed out.");
            await Task.Delay(25, CancellationToken.None);
        }
    }

    private sealed class BusOwner(KeeperEventBus bus) : IOwnerControlClient
    {
        public Task<GenerationStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new GenerationStatus());
        public Task<IReadOnlyList<KeeperEvent>> WatchEventsAsync(ulong after, IReadOnlyCollection<string> areas,
            string? generationId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(bus.Snapshot(after, areas));
        public Task<QueuedList> ListQueuedAsync(CancellationToken cancellationToken = default) => Task.FromResult(new QueuedList());
        public Task<QueuedReply> GetQueuedAsync(string requestId, CancellationToken cancellationToken = default) => Task.FromResult(new QueuedReply());
        public Task<CancelResponse> CancelAsync(string requestId, CancellationToken cancellationToken = default) => Task.FromResult(new CancelResponse());
        public Task<SetPriorityResponse> SetPriorityAsync(string requestId, RequestPriority priority, CancellationToken cancellationToken = default) => Task.FromResult(new SetPriorityResponse());
        public Task<bool> InvalidateConfigurationAsync(ulong revision, IReadOnlyCollection<string> changedAreas) => Task.FromResult(true);
        public Task<Acknowledgement> StopListenerAsync(CancellationToken cancellationToken = default) => Task.FromResult(new Acknowledgement());
    }
}
