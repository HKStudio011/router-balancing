using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.SocketOwner.ControlPlane;
using TraceFeed = RouterBalancing.Core.Engine.TraceFeed;
using router_balancing.Services;

namespace router_balancing_test.SocketOwner;

public sealed class OwnerEventRelayTests
{
    [Fact]
    public async Task Dispose_WhenWatchInFlight_CancelsUnderlyingOperation()
    {
        var owner = new BlockingOwner();
        var log = new NullLog();
        var relay = new OwnerEventRelay(owner, new TraceFeed(log), log);
        relay.Start();
        await owner.Entered.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            relay.Dispose();

            Assert.True(owner.Cancelled.IsCompleted);
        }
        finally
        {
            owner.Release();
        }
    }

    private sealed class BlockingOwner : IOwnerControlClient
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Entered => _entered.Task;
        internal Task Cancelled => _cancelled.Task;
        internal void Release() => _release.TrySetResult();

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
        public async Task<IReadOnlyList<KeeperEvent>> WatchEventsAsync(ulong afterEventId,
            IReadOnlyCollection<string> areas, string? generationId = null,
            CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult();
            try
            {
                await _release.Task.WaitAsync(cancellationToken);
                return [];
            }
            catch (OperationCanceledException)
            {
                _cancelled.TrySetResult();
                throw;
            }
        }
    }
}
