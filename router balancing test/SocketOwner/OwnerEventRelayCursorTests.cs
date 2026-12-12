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
        var owner = new ScriptedOwner(["gen-a"], Event("gen-a", 1, "a-1"), Event("gen-a", 2, "a-2"));
        var log = new NullLog();
        var feed = new TraceFeed(log);
        var relay = new OwnerEventRelay(owner, feed, log);
        relay.Start();
        await owner.WaitForCallsAsync(1);
        owner.AddEvent(Event("gen-a", 3, "a-3"));
        await owner.WaitForCallsAsync(2);
        relay.Dispose();

        Assert.Equal([0UL, 2UL], owner.AfterEventIds);
        Assert.Equal(new HashSet<string> { "a-1", "a-2", "a-3" }, RequestIds(feed));
    }

    [Fact]
    public async Task RunAsync_MultipleGenerations_UsesIndependentCursorsWithoutDuplicates()
    {
        var owner = new ScriptedOwner(["gen-a", "gen-b"],
            Event("gen-a", 1, "a-1"), Event("gen-a", 2, "a-2"), Event("gen-b", 1, "b-1"));
        var log = new NullLog();
        var feed = new TraceFeed(log);
        var relay = new OwnerEventRelay(owner, feed, log);
        relay.Start();
        await owner.WaitForCallsAsync(2);
        owner.AddEvent(Event("gen-a", 3, "a-3"));
        owner.AddEvent(Event("gen-b", 2, "b-2"));
        await owner.WaitForCallsAsync(6);
        relay.Dispose();

        Assert.Equal([0UL, 0UL, 2UL, 1UL, 3UL, 2UL], owner.AfterEventIds);
        Assert.Equal(new HashSet<string> { "a-1", "a-2", "a-3", "b-1", "b-2" }, RequestIds(feed));
    }

    [Fact]
    public async Task RunAsync_LateJoinAndRetire_StartsAtZeroAndPrunesCursor()
    {
        var owner = new ScriptedOwner(["gen-a"], Event("gen-a", 100, "a-100"), Event("gen-b", 1, "b-1"));
        owner.Membership.Enqueue(["gen-b"]);
        owner.Membership.Enqueue(["gen-b"]);
        var log = new NullLog();
        var feed = new TraceFeed(log);
        var relay = new OwnerEventRelay(owner, feed, log);
        relay.Start();
        await owner.WaitForCallsAsync(2);
        owner.AddEvent(Event("gen-b", 2, "b-2"));
        await owner.WaitForCallsAsync(3);
        relay.Dispose();

        Assert.Equal([0UL, 0UL, 1UL], owner.AfterEventIds);
        Assert.Equal(new HashSet<string> { "a-100", "b-1", "b-2" }, RequestIds(feed));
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

    private sealed class ScriptedOwner : IOwnerControlClient
    {
        private readonly List<KeeperEvent> _events;
        private readonly object _gate = new();
        private IReadOnlyList<string> _currentMembership;
        private int _statusCalls;
        private TaskCompletionSource _callsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ScriptedOwner(IReadOnlyList<string> initialMembership, params KeeperEvent[] events)
        {
            _events = events.ToList();
            _currentMembership = initialMembership;
        }

        public Queue<IReadOnlyList<string>> Membership { get; } = new();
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

        public void AddEvent(KeeperEvent item)
        {
            lock (_gate) _events.Add(item);
        }

        public Task<GenerationStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_statusCalls++ > 0 && Membership.Count > 0) _currentMembership = Membership.Dequeue();
                var status = new GenerationStatus();
                status.GenerationIds.AddRange(_currentMembership);
                return Task.FromResult(status);
            }
        }

        public Task<IReadOnlyList<KeeperEvent>> WatchEventsAsync(ulong afterEventId,
            IReadOnlyCollection<string> areas, string? generationId = null,
            CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                AfterEventIds.Add(afterEventId);
                var changed = _callsChanged;
                _callsChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                changed.TrySetResult();
                var members = _currentMembership.ToHashSet(StringComparer.Ordinal);
                IReadOnlyList<KeeperEvent> result = _events
                    .Where(item => members.Contains(item.GenerationId))
                    .Where(item => generationId is null || item.GenerationId == generationId)
                    .Where(item => item.EventId > afterEventId)
                    .ToList();
                return Task.FromResult(result);
            }
        }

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
