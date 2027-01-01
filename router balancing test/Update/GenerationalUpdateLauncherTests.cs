using System.Diagnostics;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Storage;
using RouterBalancing.SocketOwner.ControlPlane;
using router_balancing.Services;

namespace router_balancing_test.Update;

public sealed class GenerationalUpdateLauncherTests
{
    [Fact]
    public void CreateSupervisorStartInfo_KeepsUpdaterConsoleVisible()
    {
        // Updater chạy như tiến trình độc lập khi app đã tắt — console của chính nó là
        // nơi duy nhất user thấy được tiến trình/lỗi. CreateNoWindow=true + không in ra
        // đâu khiến mọi Console.Error của updater mất tiêu (bug 81BG: user không thấy
        // lý do update fail). Không redirect cũng vì launcher chỉ chờ exit, không đọc
        // pipe — redirect không ai đọc có thể treo và nuốt lỗi vào void.
        var start = GenerationalUpdateLauncher.CreateSupervisorStartInfo(
            Path.Combine(Path.GetTempPath(), "RouterBalancing.Updater.exe"),
            Path.GetTempPath());

        Assert.False(start.CreateNoWindow);
        Assert.False(start.RedirectStandardOutput);
        Assert.False(start.RedirectStandardError);
        Assert.False(start.UseShellExecute);
    }

    [Fact]
    public void ResolveConnectionSettings_UsesConfiguredPortAndLanAccess()
    {
        using var db = new TestDb();
        DbInitializer.Initialize(db.CreateFactory());
        var settings = new AppSettingsService(db.CreateFactory());
        settings.Set(SettingsKeys.Port, 9911);
        settings.Set(SettingsKeys.LanAccess, true);
        var launcher = new GenerationalUpdateLauncher(settings);

        var connection = launcher.ResolveConnectionSettings();

        Assert.Equal(9911, connection.Port);
        Assert.True(connection.LanAccess);
    }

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
    public async Task WaitForCommitAsync_FaultedSnapshot_RedactsJsonFailureReason()
    {
        var owner = new PendingOwner(initialState: "Faulted",
            failureReason: "{\"capability\":\"cap-secret\",\"prompt\":\"private prompt\",\"releaseId\":\"1.13.5\"}");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GenerationalUpdateLauncher.WaitForCommitAsync(owner));

        Assert.DoesNotContain("cap-secret", error.Message);
        Assert.DoesNotContain("private prompt", error.Message);
        Assert.Contains("1.13.5", error.Message);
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
    public void SupervisorStaging_Cleanup_DeletesOnlyPreparedDirectoryAndDoesNotThrow()
    {
        var root = Directory.CreateTempSubdirectory("rb-supervisor-cleanup-").FullName;
        var staging = Directory.CreateDirectory(Path.Combine(root, "package-a")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(root, "package-b")).FullName;
        File.WriteAllText(Path.Combine(staging, "payload.dll"), "payload");
        File.WriteAllText(Path.Combine(sibling, "keep.dll"), "keep");
        try
        {
            GenerationalUpdateLauncher.CleanupSupervisorStaging(staging);
            GenerationalUpdateLauncher.CleanupSupervisorStaging(staging);

            Assert.False(Directory.Exists(staging));
            Assert.True(File.Exists(Path.Combine(sibling, "keep.dll")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SupervisorStaging_CleanupFailure_DoesNotThrow()
    {
        var root = Directory.CreateTempSubdirectory("rb-supervisor-cleanup-lock-").FullName;
        var staging = Directory.CreateDirectory(Path.Combine(root, "package-a")).FullName;
        var lockedPath = Path.Combine(staging, "payload.dll");
        using var locked = new FileStream(lockedPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            GenerationalUpdateLauncher.CleanupSupervisorStaging(staging);

            Assert.True(Directory.Exists(staging));
        }
        finally
        {
            locked.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SupervisorStaging_LiveUpdater_IsRetainedUntilConfirmedExit()
    {
        var root = Directory.CreateTempSubdirectory("rb-supervisor-live-").FullName;
        var staging = Directory.CreateDirectory(Path.Combine(root, "package-a")).FullName;
        var start = new ProcessStartInfo { FileName = "pwsh", UseShellExecute = false };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("Start-Sleep -Seconds 30");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start updater fixture.");
        try
        {
            GenerationalUpdateLauncher.CleanupSupervisorStagingIfExited(process, staging);
            Assert.True(Directory.Exists(staging));

            process.Kill();
            await process.WaitForExitAsync();
            GenerationalUpdateLauncher.CleanupSupervisorStagingIfExited(process, staging);
            Assert.False(Directory.Exists(staging));
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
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
        string stateAfterCancel = "Aborted", string initialState = "Preparing",
        string? failureReason = null) : IOwnerHandoffClient
    {
        public Task<GenerationStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new GenerationStatus());
        public int CancelCalls { get; private set; }
        public Task<HandoffSnapshot> GetHandoffAsync(CancellationToken cancellationToken = default) => hangHandoff
            && CancelCalls == 0
            ? new TaskCompletionSource<HandoffSnapshot>().Task
            : Task.FromResult(new HandoffSnapshot
            {
                State = CancelCalls == 0 ? initialState : stateAfterCancel,
                FailureReason = failureReason ?? string.Empty,
            });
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
