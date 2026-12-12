using System.Text.Json;
using Google.Protobuf;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Engine;
using RouterBalancing.SocketOwner.ControlPlane;
using router_balancing.Services;
using RequestPriority = RouterBalancing.Contracts.Keeper.V1.RequestPriority;

namespace router_balancing_test.SocketOwner;

public sealed class OwnerEventRelayCursorTests
{
    [Fact]
    public async Task RunAsync_SingleGeneration_SecondPollStartsAfterLastEvent()
    {
        var owner = new ScriptedOwner(
            [Event("gen-a", 1, "a-1"), Event("gen-a", 2, "a-2")],
            [Event("gen-a", 3, "a-3")]);
        var log = new NullLog();
        var feed = new TraceFeed(log);
        var relay = new OwnerEventRelay(owner, feed, log);
        relay.Start();
        await owner.WaitForCallsAsync(2);
        relay.Dispose();

        Assert.Equal([0UL, 2UL], owner.AfterEventIds);
        Assert.Equal(new HashSet<string> { "a-1", "a-2", "a-3" }, RequestIds(feed));
    }

    [Fact]
    public async Task RunAsync_MultipleGenerations_UsesMinimumCursorWithoutSkippingEvents()
    {
        var owner = new ScriptedOwner(
            [Event("gen-a", 1, "a-1"), Event("gen-a", 2, "a-2"), Event("gen-b", 1, "b-1")],
            [Event("gen-a", 2, "a-2"), Event("gen-a", 3, "a-3"), Event("gen-b", 2, "b-2")],
            []);
        var log = new NullLog();
        var feed = new TraceFeed(log);
        var relay = new OwnerEventRelay(owner, feed, log);
        relay.Start();
        await owner.WaitForCallsAsync(3);
        relay.Dispose();

        Assert.Equal([0UL, 1UL, 2UL], owner.AfterEventIds);
        Assert.Equal(new HashSet<string> { "a-1", "a-2", "a-3", "b-1", "b-2" }, RequestIds(feed));
    }

    private static HashSet<string> RequestIds(TraceFeed feed) =>
        feed.Snapshot().Select(item => item.RequestId).ToHashSet(StringComparer.Ordinal);

    private static KeeperEvent Event(string generationId, ulong eventId, string requestId)
    {
        var trace = new TraceEvent(requestId, TraceStage.Received, "m", null,
            null, null, null, null, DateTimeOffset.UtcNow);
        return new KeeperEvent
        {
            GenerationId = generationId,
            EventId = eventId,
            Area = "trace",
            Payload = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(trace)),
        };
    }

    private sealed class ScriptedOwner(params IReadOnlyList<KeeperEvent>[] responses) : IOwnerControlClient
    {
        private readonly Queue<IReadOnlyList<KeeperEvent>> _responses = new(responses);
        private readonly object _gate = new();
        private TaskCompletionSource _callsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<ulong> AfterEventIds { get; } = [];

        public async Task WaitForCallsAsync(int expected)
        {
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    if (AfterEventIds.Count >= expected) return;
                    changed = _callsChanged.Task;
                }
                await changed.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        public Task<IReadOnlyList<KeeperEvent>> WatchEventsAsync(ulong afterEventId,
            IReadOnlyCollection<string> areas, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                AfterEventIds.Add(afterEventId);
                var changed = _callsChanged;
                _callsChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                changed.TrySetResult();
                return Task.FromResult(_responses.Count > 0 ? _responses.Dequeue() : []);
            }
        }

        public Task<GenerationStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new GenerationStatus());
        public Task<QueuedList> ListQueuedAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new QueuedList());
        public Task<QueuedReply> GetQueuedAsync(string requestId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new QueuedReply());
        public Task<CancelResponse> CancelAsync(string requestId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CancelResponse());
        public Task<SetPriorityResponse> SetPriorityAsync(string requestId, RequestPriority priority,
            CancellationToken cancellationToken = default) => Task.FromResult(new SetPriorityResponse());
        public Task<bool> InvalidateConfigurationAsync(ulong revision,
            IReadOnlyCollection<string> changedAreas) => Task.FromResult(true);
        public Task<Acknowledgement> StopListenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new Acknowledgement());
    }
}
