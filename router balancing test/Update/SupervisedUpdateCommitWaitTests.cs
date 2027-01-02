using Grpc.Core;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.Core.Update;
using RouterBalancing.SocketOwner.ControlPlane;
using RouterBalancing.Updater;

namespace router_balancing_test.Update;

/// <summary>
/// F2: WaitForCommitAsync của supervisor không được kết thúc lần chờ chỉ vì một poll lỗi —
/// retry poll lỗi (bound 30 lần liên tiếp), phát HandoffWaiting trong suốt lần chờ dài và
/// chỉ bỏ cuộc (kèm CancelHandoff) sau 30 poll lỗi liên tiếp.
/// </summary>
public sealed class SupervisedUpdateCommitWaitTests
{
    [Fact]
    public async Task WaitForCommit_ToleratesTransientPollFailureThenCommits()
    {
        var owner = new FlakyHandoffClient();
        var progress = new UpdateProgressReporter();

        // Throw TimeoutException tương đương kết quả WaitAsync(10s) khi poll treo thật — cùng một
        // đường retry; production 2027-01-02 fail vì một poll treo làm sập cả lần chờ.
        await SupervisedUpdateRunner.WaitForCommitAsync("role-directory", progress,
            _ => Task.FromResult<IOwnerHandoffClient>(owner));

        Assert.True(progress.Events.Any(entry => entry.Phase == "Readiness"));
    }

    [Fact]
    public async Task WaitForCommit_LongNonTerminalWait_KeepsPollingAndEmitsWaitingEvents()
    {
        var owner = new NonTerminalHandoffClient();
        var progress = new UpdateProgressReporter();
        var wait = SupervisedUpdateRunner.WaitForCommitAsync("role-directory", progress,
            _ => Task.FromResult<IOwnerHandoffClient>(owner));

        // Non-terminal liên tục hơn 3s — vẫn phải chờ + phát HandoffWaiting feed supervisor clock.
        await Task.Delay(3000);
        Assert.False(wait.IsCompleted,
            $"wait kết thúc sớm: faulted={wait.IsFaulted}, "
            + $"exception={wait.Exception?.InnerException?.GetType().Name}: {wait.Exception?.InnerException?.Message}, "
            + $"polls={owner.Polls}.");
        Assert.Contains(progress.Events, entry => entry.Phase == "HandoffWaiting");

        await wait.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(progress.Events.Any(entry => entry.Phase == "Readiness"));
    }

    [Fact]
    public async Task WaitForCommit_ConsecutivePollFailures_GivesUpAndCancels()
    {
        var owner = new AlwaysFailHandoffClient();
        var progress = new UpdateProgressReporter();

        await Assert.ThrowsAsync<TimeoutException>(() =>
            SupervisedUpdateRunner.WaitForCommitAsync("role-directory", progress,
                _ => Task.FromResult<IOwnerHandoffClient>(owner)));

        // Bỏ cuộc sau 30 poll lỗi liên tiếp phải báo Owner controlled rollback trước khi throw.
        Assert.Equal(1, owner.CancelCalls);
        Assert.False(progress.Events.Any(entry => entry.Phase == "Readiness"));
    }

    private sealed class FlakyHandoffClient : IOwnerHandoffClient
    {
        private int _polls;

        public Task<HandoffSnapshot> GetHandoffAsync(CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _polls) == 1
                ? Task.FromException<HandoffSnapshot>(
                    new TimeoutException("Simulated poll hang exceeding the 10s per-poll bound."))
                : Task.FromResult(new HandoffSnapshot { State = "Committed" });

        public Task<Acknowledgement> CancelHandoffAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new Acknowledgement { Accepted = true });
    }

    /// <summary>40 poll non-terminal (~4s) rồi Committed — đủ dài để assert "vẫn đang chờ".</summary>
    private sealed class NonTerminalHandoffClient : IOwnerHandoffClient
    {
        private int _polls;

        internal int Polls => Volatile.Read(ref _polls);

        public Task<HandoffSnapshot> GetHandoffAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new HandoffSnapshot
            {
                State = Interlocked.Increment(ref _polls) <= 40 ? "DrainingOld" : "Committed",
                // Owner mapping luôn điền Old/New; snapshot tự tạo phải giống thật (field proto null).
                Old = new GenerationStatus(),
                New = new GenerationStatus(),
            });

        public Task<Acknowledgement> CancelHandoffAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new Acknowledgement { Accepted = true });
    }

    private sealed class AlwaysFailHandoffClient : IOwnerHandoffClient
    {
        public int CancelCalls { get; private set; }

        public Task<HandoffSnapshot> GetHandoffAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<HandoffSnapshot>(
                new RpcException(new Status(StatusCode.Unavailable, "owner down")));

        public Task<Acknowledgement> CancelHandoffAsync(CancellationToken cancellationToken = default)
        {
            CancelCalls++;
            return Task.FromResult(new Acknowledgement { Accepted = true });
        }
    }
}
