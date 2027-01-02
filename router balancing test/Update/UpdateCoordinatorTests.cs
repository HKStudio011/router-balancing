using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Server;
using RouterBalancing.Core.Update;

namespace router_balancing_test.Update;

public class UpdateCoordinatorTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), $"update-coordinator-{Guid.NewGuid():N}");

    private string SnapshotPath => Path.Combine(_directory, "queue-snapshot.json");

    public UpdateCoordinatorTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static ReleaseInfo Release() =>
        new("v9.9.9", "https://github.com/HKStudio011/router-balancing/releases/tag/v9.9.9", null, []);

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition(), $"điều kiện không đạt trong 5s: {because}");
    }

    private Fixtures CreateFixtures(Action<string>? record = null,
        IGenerationalUpdateLauncher? generationalUpdater = null)
    {
        var gate = new DrainGate();
        var updates = new FakeAppUpdateService(record);
        var proxy = new FakeProxyHost(SnapshotPath, record);
        var shutdown = new RecordingShutdown(record);
        var coordinator = new UpdateCoordinator(updates, gate, proxy, shutdown, new RecordingUpdateLog(record), SnapshotPath,
            generationalUpdater);
        return new Fixtures(coordinator, gate, updates, proxy, shutdown);
    }

    [Fact]
    public async Task StartUpdateAsync_WhenBothGatesDone_WritesSnapshotThenInstallsThenQuits()
    {
        // Thứ tự bắt buộc: snapshot → install → quit; IsFinalizing phải bật TRƯỚC khi quit
        var order = new List<string>();
        using var fx = CreateFixtures(order.Add);
        fx.Shutdown.ReadFinalizing = () => fx.Coordinator.IsFinalizing;

        var startTask = fx.Coordinator.StartUpdateAsync(Release());
        await WaitUntilAsync(() => fx.Updates.DownloadStarted.IsCompleted, "download phải bắt đầu");
        fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));
        await WaitUntilAsync(() => fx.Shutdown.QuitCount == 1, "pipeline phải đi tới Quit");

        Assert.True(File.Exists(SnapshotPath));
        Assert.Equal(1, fx.Updates.InstallCalls);
        Assert.Equal(["snapshot", "install", "quit"], order);
        Assert.True(fx.Shutdown.FinalizingAtQuit, "IsFinalizing phải true tại thời điểm Quit");
        await startTask;
    }

    [Fact]
    public async Task StartUpdateAsync_MissingPreviousRelease_FailsBeforeDownloadOrInstall()
    {
        using var fixtures = CreateFixtures();
        fixtures.Updates.PreviousRelease = null;
        UpdateError? failure = null;
        fixtures.Coordinator.Failed += error => failure = error;

        await fixtures.Coordinator.StartUpdateAsync(Release());

        Assert.Equal(UpdateError.InstallFailed, failure);
        Assert.Equal(0, fixtures.Updates.DownloadCalls);
        Assert.Equal(0, fixtures.Updates.InstallCalls);
        Assert.False(fixtures.Coordinator.UpdateInProgress);
    }

    [Fact]
    public async Task StartUpdateAsync_CancelDuringPrecheck_DoesNotStartDownloadOrDrain()
    {
        using var fixtures = CreateFixtures();
        fixtures.Updates.BlockPrecheckUntilCancellation = true;
        var update = fixtures.Coordinator.StartUpdateAsync(Release());
        await fixtures.Updates.PrecheckStarted.Task;

        fixtures.Coordinator.CancelUpdate();
        await update;

        Assert.Equal(0, fixtures.Updates.DownloadCalls);
        Assert.False(fixtures.Coordinator.UpdateInProgress);
        Assert.False(fixtures.Gate.IsDraining);
    }

    [Fact]
    public async Task StartUpdateAsync_CancelBeforeGenerationalContinuation_DoesNotPrepareOrDrain()
    {
        var launcher = new FakeGenerationalUpdateLauncher();
        using var fixtures = CreateFixtures(generationalUpdater: launcher);
        fixtures.Updates.PrecheckGate = new TaskCompletionSource<ReleaseInfo?>();
        var update = fixtures.Coordinator.StartUpdateAsync(Release());
        await fixtures.Updates.PrecheckStarted.Task;

        fixtures.Coordinator.CancelUpdate();
        fixtures.Updates.PrecheckGate.SetResult(fixtures.Updates.PreviousRelease);
        await update;

        Assert.Equal(0, launcher.PrepareCalls);
        Assert.False(fixtures.Coordinator.UpdateInProgress);
        Assert.False(fixtures.Gate.IsDraining);
    }

    [Fact]
    public async Task StartUpdateAsync_CancelBeforeGenerationalFinalization_DoesNotPrepare()
    {
        var launcher = new FakeGenerationalUpdateLauncher();
        using var fixtures = CreateFixtures(generationalUpdater: launcher);
        var package = Path.Combine(_directory, "app-9.9.9.zip");
        File.WriteAllText(package, "zip");
        var update = fixtures.Coordinator.StartUpdateAsync(Release());
        await fixtures.Updates.DownloadStarted;

        fixtures.Updates.CompleteDownload(package);
        fixtures.Coordinator.CancelUpdate();
        await update;

        Assert.Equal(0, launcher.PrepareCalls);
        Assert.False(fixtures.Coordinator.UpdateInProgress);
        Assert.False(fixtures.Coordinator.IsFinalizing);
    }

    [Fact]
    public async Task StartUpdateAsync_PersistsProgressForNextAppInstance()
    {
        var launcher = new FakeGenerationalUpdateLauncher();
        using var fixtures = CreateFixtures(generationalUpdater: launcher);
        var package = Path.Combine(_directory, "app-9.9.9.zip");
        File.WriteAllText(package, "zip");
        var update = fixtures.Coordinator.StartUpdateAsync(Release());
        await fixtures.Updates.DownloadStarted;
        fixtures.Updates.CompleteDownload(package);
        await update;
        var journal = Path.Combine(_directory, "update-progress.jsonl");

        var nextApp = new UpdateProgressReporter(journal);
        var phases = nextApp.Events.Select(entry => entry.Phase).ToArray();

        Assert.Contains("Precheck", phases);
        Assert.Contains("PreviousReleaseVerified", phases);
        Assert.Contains("Download", phases);
        Assert.Contains("DrainDelegated", phases);
        Assert.Contains("Finalization", phases);
        Assert.Contains("UpdaterLaunched", phases);
        Assert.All(nextApp.Events, entry => Assert.NotEqual(default, entry.At));
    }

    [Fact]
    public async Task RecentTerminalProgress_DoesNotBlockInput()
    {
        var launcher = new FakeGenerationalUpdateLauncher();
        using var fixtures = CreateFixtures(generationalUpdater: launcher);
        var package = Path.Combine(_directory, "terminal-progress.zip");
        File.WriteAllText(package, "zip");

        var update = fixtures.Coordinator.StartUpdateAsync(Release());
        await fixtures.Updates.DownloadStarted;
        fixtures.Updates.CompleteDownload(package);
        await update;

        Assert.True(fixtures.Coordinator.HasRecentProgress);
        Assert.False(fixtures.Coordinator.ShowsBlockingUpdateOverlay);
    }

    [Fact]
    public async Task LateFailureFromPreviousRun_DoesNotOverwriteCurrentProgressOutcome()
    {
        using var fixtures = CreateFixtures();
        var package = Path.Combine(_directory, "late-run.zip");
        File.WriteAllText(package, "zip");
        var update = fixtures.Coordinator.StartUpdateAsync(Release());
        var fail = typeof(UpdateCoordinator).GetMethod("Fail",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        _ = fail.Invoke(fixtures.Coordinator,
            [UpdateError.DownloadFailed, "late failure from old run", 0]);

        Assert.DoesNotContain("RecoveryRequired",
            fixtures.Coordinator.Progress.Events.Select(entry => entry.Phase));
        fixtures.Coordinator.CancelUpdate();
        fixtures.Updates.CompleteDownload(package);
        await update;
    }

    [Fact]
    public async Task StartUpdateAsync_WhenDownloadFails_ResumesDrainAndRaisesFailed()
    {
        var diagnostics = new List<string>();
        using var fx = CreateFixtures(diagnostics.Add);
        fx.Updates.LastDownloadError = "Incomplete update download: expected 10 bytes, received 9.";
        var failed = new List<UpdateError>();
        fx.Coordinator.Failed += failed.Add;

        var startTask = fx.Coordinator.StartUpdateAsync(Release());
        await WaitUntilAsync(() => fx.Updates.DownloadStarted.IsCompleted, "download phải bắt đầu");
        fx.Updates.CompleteDownload(null);
        await startTask;

        Assert.Equal(UpdateError.DownloadFailed, Assert.Single(failed));
        // Review Focus: dispatcher không được park vĩnh viễn sau khi update fail
        Assert.False(fx.Gate.IsDraining);
        Assert.False(fx.Coordinator.UpdateInProgress);
        Assert.Equal(0, fx.Proxy.WriteCalls);
        Assert.Equal(0, fx.Shutdown.QuitCount);
        Assert.Contains(diagnostics, message => message.Contains("expected 10 bytes, received 9", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartUpdateAsync_WhenSnapshotFails_ResumesDrainAndRaisesFailed()
    {
        using var fx = CreateFixtures();
        fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));
        fx.Proxy.WriteResult = false;
        var failed = new List<UpdateError>();
        fx.Coordinator.Failed += failed.Add;

        await fx.Coordinator.StartUpdateAsync(Release());

        Assert.Equal(UpdateError.SnapshotFailed, Assert.Single(failed));
        Assert.False(fx.Gate.IsDraining);
        Assert.False(fx.Coordinator.UpdateInProgress);
        Assert.Equal(1, fx.Proxy.WriteCalls);
        Assert.Equal(0, fx.Updates.InstallCalls);
        Assert.Equal(0, fx.Shutdown.QuitCount);
    }

    [Fact]
    public async Task StartUpdateAsync_WhenInstallFails_DeletesSnapshotAndResumesDrain()
    {
        using var fx = CreateFixtures();
        fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));
        fx.Updates.InstallResult = false;
        var failed = new List<UpdateError>();
        fx.Coordinator.Failed += failed.Add;

        await fx.Coordinator.StartUpdateAsync(Release());

        // Review Focus #5: file snapshot đã ghi phải bị xoá — tránh boot sau restore oan queue
        Assert.False(File.Exists(SnapshotPath));
        Assert.Equal(UpdateError.InstallFailed, Assert.Single(failed));
        Assert.False(fx.Gate.IsDraining);
        Assert.False(fx.Coordinator.UpdateInProgress);
        Assert.Equal(1, fx.Proxy.WriteCalls); // đã ghi file trước khi install fail
        Assert.Equal(0, fx.Shutdown.QuitCount);
    }

    [Fact]
    public async Task StartUpdateAsync_WhenProxyInFlightPositive_WaitsBeforeSnapshot()
    {
        using var fx = CreateFixtures();
        fx.Proxy.InFlight = 1;

        var startTask = fx.Coordinator.StartUpdateAsync(Release());
        await WaitUntilAsync(() => fx.Updates.DownloadStarted.IsCompleted, "download phải bắt đầu");
        fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));

        // Ít nhất 1 chu kỳ poll (500ms) sau khi download xong — in-flight còn 1 thì không được snapshot
        await Task.Delay(700);
        Assert.Equal(0, fx.Proxy.WriteCalls);
        Assert.False(File.Exists(SnapshotPath));
        Assert.True(fx.Coordinator.UpdateInProgress);

        fx.Proxy.InFlight = 0;
        await WaitUntilAsync(() => fx.Proxy.WriteCalls == 1, "in-flight về 0 phải proceed tới snapshot");
        await WaitUntilAsync(() => File.Exists(SnapshotPath), "file snapshot phải được ghi sau khi in-flight về 0");
        await WaitUntilAsync(() => fx.Shutdown.QuitCount == 1, "pipeline phải đi tới Quit");
        await startTask;
    }

    [Fact]
    public async Task StartUpdateAsync_WhenProxyNotRunning_SkipsSnapshotAndProceedsToInstall()
    {
        // Spec §9.2: proxy Stop/Start từ Dashboard (hoặc chưa StartAsync lúc startup) —
        // không có queue để persist, gate 2 phải "xong ngay", update vẫn cài được.
        using var fx = CreateFixtures();
        fx.Proxy.IsRunning = false;
        fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));

        await fx.Coordinator.StartUpdateAsync(Release());

        Assert.Equal(0, fx.Proxy.WriteCalls); // không gọi TryWrite khi host chưa chạy
        Assert.False(File.Exists(SnapshotPath));
        Assert.Equal(1, fx.Updates.InstallCalls);
        Assert.Equal(1, fx.Shutdown.QuitCount);
        // Sau Quit thành công state không reset (process phải chết) — không assert gate/flags
    }

    [Fact]
    public async Task CancelUpdate_BeforeFinalize_CancelsDownloadAndResumes()
    {
        using var fx = CreateFixtures();
        var cancelled = 0;
        bool? inProgressAtEvent = null;
        fx.Coordinator.Cancelled += () =>
        {
            // Review Finding 1: Cancelled phải fire TRƯỚC khi reset cờ — handler thấy UpdateInProgress=true
            inProgressAtEvent = fx.Coordinator.UpdateInProgress;
            cancelled++;
        };

        var startTask = fx.Coordinator.StartUpdateAsync(Release());
        await WaitUntilAsync(() => fx.Updates.DownloadStarted.IsCompleted, "download phải bắt đầu");
        fx.Coordinator.CancelUpdate();
        fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));
        await startTask;

        Assert.Equal(1, cancelled);
        Assert.True(inProgressAtEvent, "UpdateInProgress phải còn true khi Cancelled fire");
        Assert.False(fx.Gate.IsDraining);
        Assert.False(fx.Coordinator.UpdateInProgress);
        Assert.Equal(0, fx.Proxy.WriteCalls);
        Assert.Equal(0, fx.Shutdown.QuitCount);
        Assert.False(File.Exists(SnapshotPath));
        Assert.True(fx.Updates.CancellationObserved, "CancelUpdate phải cancel đúng token đang giữ network read");
    }

    [Fact]
    public async Task StartUpdateAsync_AfterCancel_WaitsForPreviousRunBeforeStartingDownload()
    {
        using var fx = CreateFixtures();
        var first = fx.Coordinator.StartUpdateAsync(Release());
        await WaitUntilAsync(() => fx.Updates.DownloadStarted.IsCompleted, "first download phải bắt đầu");
        Task? second = null;
        fx.Coordinator.Changed += () =>
        {
            if (second is null && !fx.Coordinator.UpdateInProgress)
                second = fx.Coordinator.StartUpdateAsync(Release());
        };
        fx.Coordinator.CancelUpdate();
        try
        {
            var earlySecondDownload = await Task.WhenAny(fx.Updates.SecondDownloadStarted,
                Task.Delay(TimeSpan.FromSeconds(1)));
            Assert.NotEqual(fx.Updates.SecondDownloadStarted, earlySecondDownload);
        }
        finally
        {
            fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));
            await first;
            if (second is not null)
            {
                await fx.Updates.SecondDownloadStarted.WaitAsync(TimeSpan.FromSeconds(5));
                fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));
                await second;
            }
        }

        Assert.Equal(2, fx.Updates.DownloadCalls);
    }

    [Fact]
    public async Task GenerationalUpdate_WhenCancelledDownloadReturnsNull_DoesNotRaiseFailed()
    {
        using var fx = CreateFixtures(generationalUpdater: new FakeGenerationalUpdateLauncher());
        var failed = new List<UpdateError>();
        fx.Coordinator.Failed += failed.Add;
        var start = fx.Coordinator.StartUpdateAsync(Release());
        await WaitUntilAsync(() => fx.Updates.DownloadStarted.IsCompleted, "download phải bắt đầu");
        fx.Coordinator.CancelUpdate();

        fx.Updates.CompleteDownload(null);
        await start;

        Assert.Empty(failed);
    }

    [Fact]
    public async Task GenerationalUpdate_DuringDownload_ReportsPendingWorkInFlightCount()
    {
        // Bug: generational path không gọi SetInFlightCount → modal luôn hiện "0 request"
        var launcher = new FakeGenerationalUpdateLauncher();
        using var fx = CreateFixtures(generationalUpdater: launcher);
        fx.Proxy.InFlight = 3;
        var package = Path.Combine(_directory, "app-9.9.9.zip");
        File.WriteAllText(package, "zip");

        var update = fx.Coordinator.StartUpdateAsync(Release());
        await fx.Updates.DownloadStarted;
        await WaitUntilAsync(() => fx.Coordinator.InFlightCount == 3, "generational path phải báo pending work trong lúc download");
        fx.Updates.CompleteDownload(package);
        await update;

        Assert.Equal(1, launcher.PrepareCalls);
        Assert.Equal(1, fx.Shutdown.QuitCount);
    }

    [Fact]
    public async Task CancelUpdate_DuringFinalize_IsNoOp()
    {
        using var fx = CreateFixtures();
        var cancelled = 0;
        fx.Coordinator.Cancelled += () => cancelled++;
        fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));
        // Chặn TryWrite để giữ pipeline đứng trong trạng thái finalise
        var writeBlock = fx.Proxy.BlockWrites();

        var startTask = fx.Coordinator.StartUpdateAsync(Release());
        await WaitUntilAsync(() => fx.Coordinator.IsFinalizing, "pipeline phải vào finalise");
        fx.Coordinator.CancelUpdate();

        Assert.Equal(0, cancelled);
        Assert.True(fx.Gate.IsDraining);
        Assert.True(fx.Coordinator.UpdateInProgress);

        writeBlock.SetResult(true);
        await WaitUntilAsync(() => fx.Shutdown.QuitCount == 1, "huỷ trong finalise là no-op — pipeline vẫn quit");
        await startTask;
    }

    [Fact]
    public async Task StartUpdateAsync_WhenAlreadyInProgress_Throws()
    {
        using var fx = CreateFixtures();
        var first = fx.Coordinator.StartUpdateAsync(Release());
        await WaitUntilAsync(() => fx.Coordinator.UpdateInProgress, "update đầu tiên phải đang chạy");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fx.Coordinator.StartUpdateAsync(Release()));

        fx.Coordinator.CancelUpdate();
        fx.Updates.CompleteDownload(null);
        await first;
    }

    [Fact]
    public async Task Dispose_CancelsPendingUpdate()
    {
        using var fx = CreateFixtures();
        var cancelled = 0;
        fx.Coordinator.Cancelled += () => cancelled++;

        var startTask = fx.Coordinator.StartUpdateAsync(Release());
        await WaitUntilAsync(() => fx.Coordinator.UpdateInProgress, "update phải đang chạy");
        fx.Coordinator.Dispose();
        fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));
        await WaitUntilAsync(() => startTask.IsCompleted, "pipeline phải thoát sau Dispose");

        Assert.False(fx.Coordinator.UpdateInProgress);
        Assert.False(fx.Gate.IsDraining);
        // Dispose là teardown của app, không phải hành động người dùng — không bắn Cancelled
        Assert.Equal(0, cancelled);
        Assert.Equal(0, fx.Proxy.WriteCalls);
        Assert.Equal(0, fx.Shutdown.QuitCount);
    }

    [Fact]
    public async Task StartUpdateAsync_WhenDownloadFails_HandlerSeesInProgressTrue_AndReentrantStartThrows()
    {
        // Review Finding 1: Failed phải fire TRƯỚC khi reset cờ — handler thấy UpdateInProgress=true
        // nên re-entrant Start bị chặn; nếu không, CancelDrain chạy SAU handler sẽ mở gate của run mới.
        using var fx = CreateFixtures();
        bool? inProgressAtEvent = null;
        Task? reentrant = null;
        fx.Coordinator.Failed += _ =>
        {
            inProgressAtEvent = fx.Coordinator.UpdateInProgress;
            reentrant = fx.Coordinator.StartUpdateAsync(Release());
        };

        var startTask = fx.Coordinator.StartUpdateAsync(Release());
        await WaitUntilAsync(() => fx.Updates.DownloadStarted.IsCompleted, "download phải bắt đầu");
        fx.Updates.CompleteDownload(null);
        await startTask;

        Assert.True(inProgressAtEvent, "UpdateInProgress phải còn true khi Failed fire");
        Assert.NotNull(reentrant);
        // Guard ném trước await đầu tiên → task faulted ngay khi StartUpdateAsync trả về
        Assert.True(reentrant.IsFaulted, "re-entrant Start phải throw InvalidOperationException");
        Assert.IsType<InvalidOperationException>(reentrant.Exception!.InnerException);
        Assert.False(fx.Coordinator.UpdateInProgress);
        Assert.False(fx.Gate.IsDraining);
    }

    [Fact]
    public async Task StartUpdateAsync_PollReadsInFlight_ViaAsyncVariantWithRunToken()
    {
        // F4: poll trước đây gọi sync GetTotalInFlight — impl MAUI (SocketOwnerProxyHost)
        // sync-over-async, block pool thread qua mỗi vòng poll khi gRPC treo. Poll phải đi
        // qua async variant và propagate token của run để CancelUpdate huỷ được lần đọc đang treo.
        using var fx = CreateFixtures();
        fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));

        await fx.Coordinator.StartUpdateAsync(Release());

        Assert.True(fx.Proxy.AsyncInFlightCalls >= 1, "poll phải đọc in-flight qua GetTotalInFlightAsync");
        Assert.True(fx.Proxy.LastAsyncToken.CanBeCanceled,
            "poll phải propagate token của run — CancellationToken.None không huỷ được khi CancelUpdate");
    }

    [Fact]
    public async Task StartUpdateAsync_WhenInFlightReadHangsAndUserCancels_FiresCancelledWithoutFailed()
    {
        // N-1: in-flight read treo (gRPC kẹt) + người dùng CancelUpdate — read bị huỷ phải là
        // thoát poll im lặng; nếu lọt vào catch generic thì Fail(DrainFailed) bắn RecoveryRequired
        // + error toast cho CHÍNH hành động huỷ của người dùng.
        using var fx = CreateFixtures();
        fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));
        fx.Proxy.HangInFlightReads = true;
        var failed = new List<UpdateError>();
        var cancelled = 0;
        fx.Coordinator.Failed += failed.Add;
        fx.Coordinator.Cancelled += () => cancelled++;

        var startTask = fx.Coordinator.StartUpdateAsync(Release());
        await WaitUntilAsync(() => fx.Proxy.AsyncInFlightCalls >= 1, "poll phải bắt đầu lần đọc in-flight");
        fx.Coordinator.CancelUpdate();
        await startTask;

        Assert.Equal(1, cancelled);
        Assert.Empty(failed);
        Assert.Equal(0, fx.Proxy.WriteCalls);
        Assert.Equal(0, fx.Updates.InstallCalls);
        Assert.False(fx.Gate.IsDraining);
        Assert.False(fx.Coordinator.UpdateInProgress);
    }

    [Fact]
    public async Task StartUpdateAsync_WhenGetTotalInFlightThrows_FailsAndResumesDrain()
    {
        // Review Finding 2a: seed ném lỗi sau BeginDrain không được để gate đóng + UpdateInProgress kẹt true
        using var fx = CreateFixtures();
        fx.Proxy.InFlightFailAfterCalls = 0; // mọi lần đọc đều ném
        var failed = new List<UpdateError>();
        fx.Coordinator.Failed += failed.Add;

        await fx.Coordinator.StartUpdateAsync(Release());

        Assert.Equal(UpdateError.DrainFailed, Assert.Single(failed));
        Assert.False(fx.Gate.IsDraining);
        Assert.False(fx.Coordinator.UpdateInProgress);
        Assert.Equal(0, fx.Proxy.WriteCalls);
        Assert.Equal(0, fx.Updates.InstallCalls);
    }

    [Fact]
    public async Task StartUpdateAsync_WhenPollInFlightReadThrows_FailsWithoutSnapshot()
    {
        // Review Minor 3: poll ném lỗi không được để pollTask fault rồi proceed snapshot khi chưa verify == 0
        using var fx = CreateFixtures();
        fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));
        fx.Proxy.InFlightFailAfterCalls = 1; // seed (lần 1) OK, poll (lần 2+) ném
        var failed = new List<UpdateError>();
        fx.Coordinator.Failed += failed.Add;

        await fx.Coordinator.StartUpdateAsync(Release());

        Assert.True(failed.Count == 1 && failed[0] == UpdateError.DrainFailed,
            $"Unexpected outcomes: {string.Join(", ", failed)}");
        Assert.Equal(0, fx.Proxy.WriteCalls); // không snapshot khi chưa xác minh in-flight == 0
        Assert.Equal(0, fx.Updates.InstallCalls);
        Assert.False(fx.Gate.IsDraining);
        Assert.False(fx.Coordinator.UpdateInProgress);
    }

    [Fact]
    public async Task StartUpdateAsync_WhenPollFails_WithPendingDownload_PipelineTerminates()
    {
        // Review Round 2 Important: Fail từ poll phải huỷ CTS của run — nếu không pipeline
        // kẹt vô hạn tại `await downloadTask` và run cũ có thể finalise chồng lên run mới.
        using var fx = CreateFixtures();
        fx.Proxy.InFlightFailAfterCalls = 1; // seed (lần 1) OK, poll (lần 2) ném — download chưa xong
        var failed = new List<UpdateError>();
        var cancelled = 0;
        fx.Coordinator.Failed += failed.Add;
        fx.Coordinator.Cancelled += () => cancelled++;

        var startTask = fx.Coordinator.StartUpdateAsync(Release());
        await WaitUntilAsync(() => failed.Count == 1, "poll fault phải bắn Failed");
        fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));
        await WaitUntilAsync(() => startTask.IsCompleted, "pipeline phải thoát sau Fail từ poll");

        await Task.Delay(700);

        Assert.Equal(UpdateError.DrainFailed, Assert.Single(failed));
        Assert.Equal(0, cancelled); // Fail không phải hành động người dùng — không bắn Cancelled
        Assert.Equal(0, fx.Proxy.WriteCalls);
        Assert.Equal(0, fx.Updates.InstallCalls);
        Assert.Equal(0, fx.Shutdown.QuitCount);
        Assert.False(fx.Gate.IsDraining);
        Assert.False(fx.Coordinator.UpdateInProgress);
    }

    [Fact]
    public async Task FailedHandler_NestedDisposeThenStart_OldCompletionDoesNotFinalizeRunTwo()
    {
        // Review Round 2 Minor: release của run #1 (sau khi handler đã Dispose + Start run #2)
        // là no-op theo runId — nếu không CancelDrain/t reset muộn sẽ phá run mới.
        using var fx = CreateFixtures();
        fx.Proxy.InFlightFailAfterCalls = 1; // run #1: seed OK, poll ném → Failed
        var failed = new List<UpdateError>();
        fx.Coordinator.Failed += failed.Add;
        var handlerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? startRun2 = null;

        fx.Coordinator.Failed += _ =>
        {
            if (startRun2 is not null)
            {
                return;
            }

            fx.Proxy.InFlightFailAfterCalls = int.MaxValue; // run #2 không được poll-fail
            fx.Coordinator.Dispose();
            startRun2 = fx.Coordinator.StartUpdateAsync(Release());
            handlerDone.TrySetResult();
        };

        var startRun1 = fx.Coordinator.StartUpdateAsync(Release());
        await WaitUntilAsync(() => failed.Count == 1, "poll fault phải bắn Failed");
        await WaitUntilAsync(() => handlerDone.Task.IsCompleted, "handler phải chạy xong");
        Assert.Single(failed);
        Assert.NotNull(startRun2);
        Assert.Equal(1, fx.Updates.DownloadCalls);

        fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));
        await fx.Updates.SecondDownloadStarted.WaitAsync(TimeSpan.FromSeconds(5));
        await startRun1;
        Assert.True(fx.Coordinator.UpdateInProgress, "run #2 còn sống sau release trailing của run #1");
        Assert.True(fx.Gate.IsDraining, "gate của run #2 không được mở nhầm bởi run #1");
        Assert.False(fx.Coordinator.IsFinalizing);
        Assert.Equal(0, fx.Proxy.WriteCalls);
        Assert.Equal(0, fx.Updates.InstallCalls);
        Assert.Equal(0, fx.Shutdown.QuitCount);

        fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));
        await WaitUntilAsync(() => startRun2.IsCompleted, "run #2 phải hoàn tất bình thường");
        Assert.Equal(1, fx.Proxy.WriteCalls);
        Assert.Equal(1, fx.Updates.InstallCalls);
        Assert.Equal(1, fx.Shutdown.QuitCount);
    }

    [Fact]
    public async Task StartUpdateAsync_WhenQuitThrows_ResumesDrainAndResetsState()
    {
        // Review Finding 2b: Quit ném lỗi = process vẫn sống — không được kẹt IsFinalizing + gate đóng
        using var fx = CreateFixtures();
        fx.Updates.CompleteDownload(Path.Combine(_directory, "app-9.9.9.zip"));
        fx.Shutdown.ThrowOnQuit = true;

        await fx.Coordinator.StartUpdateAsync(Release());

        Assert.False(fx.Gate.IsDraining);
        Assert.False(fx.Coordinator.UpdateInProgress);
        Assert.False(fx.Coordinator.IsFinalizing);
        // Update thật sự đã thành công trước khi Quit lỗi
        Assert.Equal(1, fx.Updates.InstallCalls);
        Assert.Equal(1, fx.Proxy.WriteCalls);
        // Quit lỗi = process vẫn sống — snapshot phải bị xoá như các nhánh install-fail,
        // lần boot sau không được restore oan queue của phiên bản cũ
        Assert.False(File.Exists(SnapshotPath));
    }

    // ===== Test doubles =====

    private sealed record Fixtures(
        UpdateCoordinator Coordinator,
        DrainGate Gate,
        FakeAppUpdateService Updates,
        FakeProxyHost Proxy,
        RecordingShutdown Shutdown) : IDisposable
    {
        public void Dispose() => Coordinator.Dispose();
    }

    private sealed class RecordingUpdateLog(Action<string>? record) : ILogService
    {
        public event Action<LogEntry>? LogAdded { add { } remove { } }
        public void Write(LogEntry entry) { }
        public void Info(string message, LogCategory category = LogCategory.App) { }
        public void Warn(string message, LogCategory category = LogCategory.App) => record?.Invoke(message);
        public void Error(string message, Exception? exception = null, LogCategory category = LogCategory.App) { }
        public void LogRequestUsage(string? requestId, long? clientKeyId, int promptTokens, int completionTokens) { }
        public IReadOnlyList<LogEntry> Query(LogQuery query) => [];
        public int Count(LogQuery query) => 0;
    }

    /// <summary>Fake IAppUpdateService — download kiểm soát bằng TCS, install trả cờ set được.</summary>
    private sealed class FakeAppUpdateService(Action<string>? record = null) : IAppUpdateService
    {
        private readonly object _downloadGate = new();
        private readonly Queue<TaskCompletionSource<string?>> _downloads = new();
        private readonly Queue<string?> _earlyResults = new();
        private readonly TaskCompletionSource _downloadStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondDownloadStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _downloadCalls;
        private int _installCalls;
        private int _cancellationObserved;

        public string CurrentVersion => "9.9.8.0";

        public Task DownloadStarted => _downloadStarted.Task;
        public Task SecondDownloadStarted => _secondDownloadStarted.Task;
        public int DownloadCalls => Volatile.Read(ref _downloadCalls);

        public string? DownloadedZipPath { get; set; }

        public string? LastDownloadError { get; set; }

        public bool CancellationObserved => Volatile.Read(ref _cancellationObserved) == 1;

        public bool InstallResult { get; set; } = true;

        public int InstallCalls => Volatile.Read(ref _installCalls);

        public ReleaseInfo? PreviousRelease { get; set; } = new("v9.9.7", "https://example.invalid/previous", null, []);

        public TaskCompletionSource PrecheckStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<ReleaseInfo?>? PrecheckGate { get; set; }
        public bool BlockPrecheckUntilCancellation { get; set; }

        public async Task<ReleaseInfo?> CheckPreviousReleaseAsync(CancellationToken cancellationToken = default)
        {
            PrecheckStarted.TrySetResult();
            if (BlockPrecheckUntilCancellation) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (PrecheckGate is not null) return await PrecheckGate.Task;
            return PreviousRelease;
        }

        public Task<ReleaseInfo?> CheckForUpdatesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<ReleaseInfo?>(null);

        public bool IsUpdateAvailable(ReleaseInfo release) => false;

        public Task<string?> DownloadUpdateAsync(ReleaseInfo release, IProgress<int>? progress,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.Register(() => Volatile.Write(ref _cancellationObserved, 1));
            var download = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_downloadGate)
            {
                if (_earlyResults.Count > 0) download.TrySetResult(_earlyResults.Dequeue());
                else _downloads.Enqueue(download);
            }
            var call = Interlocked.Increment(ref _downloadCalls);
            if (call == 1) _downloadStarted.TrySetResult();
            if (call == 2) _secondDownloadStarted.TrySetResult();
            return download.Task;
        }

        public void CompleteDownload(string? path)
        {
            lock (_downloadGate)
            {
                if (_downloads.Count > 0) _downloads.Dequeue().TrySetResult(path);
                else _earlyResults.Enqueue(path);
            }
        }

        public Task<bool> InstallUpdateAsync()
        {
            // Ghi nhận trước khi trả kết quả — thứ tự "snapshot → install → quit" kiểm chứng được
            record?.Invoke("install");
            Interlocked.Increment(ref _installCalls);
            return Task.FromResult(InstallResult);
        }
    }

    private sealed class FakeGenerationalUpdateLauncher : IGenerationalUpdateLauncher
    {
        public int PrepareCalls { get; private set; }
        public Task<bool> PrepareAsync(string zipPath, string releaseId)
        {
            PrepareCalls++;
            return Task.FromResult(true);
        }
    }

    /// <summary>Fake IProxyHost — chỉ GetTotalInFlight/GetTotalPendingWork/TryWriteQueueSnapshotAsync hoạt động, còn lại ném NotSupportedException.</summary>
    private sealed class FakeProxyHost(string snapshotPath, Action<string>? record = null) : IProxyHost
    {
        private int _inFlight;
        private int _inFlightCalls;
        private int _writeCalls;
        private int _asyncInFlightCalls;
        private CancellationToken _lastAsyncToken;
        private TaskCompletionSource<bool>? _writeBlock;

        public int InFlight
        {
            get => Volatile.Read(ref _inFlight);
            set => Volatile.Write(ref _inFlight, value);
        }

        public bool WriteResult { get; set; } = true;

        /// <summary>Trạng thái host — coordinator bỏ qua snapshot khi false (spec §9.2).</summary>
        public bool IsRunning { get; set; } = true;

        public int WriteCalls => Volatile.Read(ref _writeCalls);

        /// <summary>
        /// Ném lỗi từ lần đọc thứ <c>InFlightFailAfterCalls + 1</c> — mô phỏng DI hỏng giữa chừng
        /// (0 = mọi lần đọc đều ném, 1 = seed OK poll ném, mặc định không bao giờ ném).
        /// </summary>
        public int InFlightFailAfterCalls { get; set; } = int.MaxValue;

        /// <summary>Chặn TryWrite cho tới khi test giải phóng — giữ pipeline trong trạng thái finalise.</summary>
        public TaskCompletionSource<bool> BlockWrites()
        {
            _writeBlock = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _writeBlock;
        }

        public int GetTotalInFlight()
        {
            if (Interlocked.Increment(ref _inFlightCalls) > InFlightFailAfterCalls)
            {
                throw new InvalidOperationException("in-flight read failed");
            }

            return InFlight;
        }

        /// <summary>Số lần đọc in-flight qua async variant + token cuối nhận được (F4).</summary>
        public int AsyncInFlightCalls => Volatile.Read(ref _asyncInFlightCalls);

        public CancellationToken LastAsyncToken => _lastAsyncToken;

        /// <summary>True = lần đọc async treo tới khi token bị huỷ — mô phỏng gRPC kẹt khi CancelUpdate (N-1).</summary>
        public bool HangInFlightReads { get; set; }

        /// <summary>Async variant delegate về sync để injection/failure counting giữ nguyên semantics.</summary>
        public async Task<int> GetTotalInFlightAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _asyncInFlightCalls);
            _lastAsyncToken = cancellationToken;
            if (HangInFlightReads)
            {
                // Chờ token bị huỷ rồi ném OCE — cùng hợp đồng với
                // OwnerControlGrpcClient.NormalizeCancellationAsync ở production.
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return await Task.FromResult(GetTotalInFlight());
        }

        public int GetTotalPendingWork() => InFlight;

        public async Task<bool> TryWriteQueueSnapshotAsync()
        {
            var block = _writeBlock;
            if (block is not null)
            {
                await block.Task;
            }

            Interlocked.Increment(ref _writeCalls);
            if (!WriteResult)
            {
                return false;
            }

            // Ghi file thật vào đúng đường dẫn coordinator nhận — test install-fail kiểm chứng file bị xoá
            await File.WriteAllTextAsync(snapshotPath, """{"version":1,"requests":[]}""");
            record?.Invoke("snapshot");
            return true;
        }

        public int? Port => throw new NotSupportedException();

        public event Action? StateChanged
        {
            add => throw new NotSupportedException();
            remove => throw new NotSupportedException();
        }

        public Task StartAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task StopAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RestartAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IReadOnlyList<QueuedTraceItem> QueuedSnapshot() => throw new NotSupportedException();

        public RequestCancelResult CancelRequest(string id) => throw new NotSupportedException();

        public QueuedRequestInfo? TryGetQueued(string id) => throw new NotSupportedException();

        public RequestPriorityResult SetRequestPriority(string id, RequestPriority priority) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync() => throw new NotSupportedException();
    }

    /// <summary>IAppShutdown ghi nhận số lần Quit — ReadFinalizing capture state coordinator đúng lúc Quit.</summary>
    private sealed class RecordingShutdown(Action<string>? record = null) : IAppShutdown
    {
        private int _quitCount;

        public int QuitCount => Volatile.Read(ref _quitCount);

        /// <summary>Đọc IsFinalizing của coordinator tại thời điểm Quit chạy.</summary>
        public Func<bool>? ReadFinalizing { get; set; }

        public bool? FinalizingAtQuit { get; private set; }

        /// <summary>Quit ném exception — mô phỏng app không đóng được (process vẫn sống).</summary>
        public bool ThrowOnQuit { get; set; }

        public void Quit()
        {
            if (ThrowOnQuit)
            {
                throw new InvalidOperationException("simulated quit failure");
            }

            FinalizingAtQuit = ReadFinalizing?.Invoke();
            record?.Invoke("quit");
            Interlocked.Increment(ref _quitCount);
        }
    }
}
