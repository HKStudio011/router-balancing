using System.Diagnostics;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.SocketOwner.ControlPlane;
using router_balancing.Services;

namespace router_balancing_test.Update;

public sealed class GenerationalUpdateLauncherTests
{
    [Fact]
    public async Task WaitForCommitAsync_NonTerminal_ThrowsTimeout()
    {
        var owner = new PendingOwner();

        await Assert.ThrowsAsync<TimeoutException>(() =>
            GenerationalUpdateLauncher.WaitForCommitAsync(owner, TimeSpan.FromMilliseconds(50)));
        Assert.Equal(1, owner.CancelCalls);
    }

    [Fact]
    public async Task WaitForCommitAsync_CancelNotAccepted_ReportsConfirmationFailure()
    {
        var owner = new PendingOwner(cancelAccepted: false);

        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            GenerationalUpdateLauncher.WaitForCommitAsync(owner, TimeSpan.FromMilliseconds(50)));

        Assert.Contains("not accepted", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WaitForCommitAsync_RollbackFailure_ReportsRecoveryRequired()
    {
        var owner = new PendingOwner(stateAfterCancel: "RecoveryRequired");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GenerationalUpdateLauncher.WaitForCommitAsync(owner, TimeSpan.FromMilliseconds(50)));

        Assert.Contains("RecoveryRequired", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WaitForCommitAsync_CommittedDuringCancellation_ReturnsCommittedSnapshot()
    {
        var owner = new PendingOwner(stateAfterCancel: "Committed");

        var snapshot = await GenerationalUpdateLauncher.WaitForCommitAsync(owner, TimeSpan.FromMilliseconds(50));

        Assert.Equal("Committed", snapshot.State);
    }

    [Fact]
    public async Task WaitForCommitAsync_WhenHandoffRpcHangs_ThrowsTimeout()
    {
        var owner = new PendingOwner(hangHandoff: true);

        var wait = GenerationalUpdateLauncher.WaitForCommitAsync(owner, TimeSpan.FromMilliseconds(50));
        var completed = await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(wait, completed);
        await Assert.ThrowsAsync<TimeoutException>(() => wait);
    }

    [Fact]
    public async Task WaitForProcessExitAsync_Timeout_StopsExactProcessAndThrows()
    {
        var start = new ProcessStartInfo
        {
            FileName = "pwsh",
            UseShellExecute = false,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("Start-Sleep -Seconds 30");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start timeout fixture.");

        await Assert.ThrowsAsync<TimeoutException>(() =>
            GenerationalUpdateLauncher.WaitForProcessExitAsync(process, TimeSpan.FromMilliseconds(50)));
        Assert.True(process.HasExited);
    }

    private sealed class PendingOwner(bool hangHandoff = false, bool cancelAccepted = true,
        string stateAfterCancel = "Aborted") : IOwnerHandoffClient
    {
        public Task<GenerationStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new GenerationStatus());
        public int CancelCalls { get; private set; }
        public Task<HandoffSnapshot> GetHandoffAsync(CancellationToken cancellationToken = default) => hangHandoff
            && CancelCalls == 0
            ? new TaskCompletionSource<HandoffSnapshot>().Task
            : Task.FromResult(new HandoffSnapshot { State = CancelCalls == 0 ? "Preparing" : stateAfterCancel });
        public Task<Acknowledgement> CancelHandoffAsync(CancellationToken cancellationToken = default)
        {
            CancelCalls++;
            return Task.FromResult(new Acknowledgement { Accepted = cancelAccepted });
        }
        public Task RegisterAsync(Guid generationId, string pipeName) => Task.CompletedTask;
        public Task<QueuedList> ListQueuedAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new QueuedList());
        public Task<QueuedReply> GetQueuedAsync(string requestId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new QueuedReply());
        public Task<CancelResponse> CancelAsync(string requestId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CancelResponse());
        public Task<SetPriorityResponse> SetPriorityAsync(string requestId, RequestPriority priority,
            CancellationToken cancellationToken = default) => Task.FromResult(new SetPriorityResponse());
        public Task<bool> InvalidateConfigurationAsync(ulong revision, IReadOnlyCollection<string> changedAreas) =>
            Task.FromResult(true);
        public Task<IReadOnlyList<KeeperEvent>> WatchEventsAsync(ulong afterEventId,
            IReadOnlyCollection<string> areas, string? generationId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<KeeperEvent>>([]);
        public Task<Acknowledgement> StopListenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new Acknowledgement());
        public Task<Acknowledgement> ShutdownAsync() => Task.FromResult(new Acknowledgement());
        public Task<Acknowledgement> PrepareHandoffAsync(PrepareHandoffRequest request) =>
            Task.FromResult(new Acknowledgement());
        public void Dispose() { }
    }
}
