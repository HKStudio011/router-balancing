using System.Net;
using System.Text;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Dataset;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Settings;
using RouterBalancing.SocketOwner.Handoff;
using router_balancing_test.Keeper;
using router_balancing_test.Update;

namespace router_balancing_test.Handoff;

public sealed class DatasetHandoffTests
{
    [Fact]
    public async Task Activate_DatasetDrainFailure_RollbackPreservesPendingAndNewRecords()
    {
        var oldUpstream = new GatedUpstream(validChatResponse: true);
        var newUpstream = new GatedUpstream(validChatResponse: true);
        await using var fixture = new Processes.HandoffProcessFixture(oldUpstream, newUpstream);
        var datasetDirectory = NewTempDirectory("dataset-drain-rollback");
        fixture.Settings.Set(SettingsKeys.DatasetExportEnabled, true);
        fixture.Settings.Set(SettingsKeys.DatasetExportPath, datasetDirectory);
        await fixture.StartAsync();
        oldUpstream.Release();
        newUpstream.Release();
        var clientKey = await fixture.CreateClientKeyAsync();
        var firstRequestId = await SendAsync(fixture, clientKey);
        await DatasetEvidenceReader.WaitForSingleRecordAsync(datasetDirectory, firstRequestId,
            TimeSpan.FromSeconds(10));

        var invalidPath = Path.Combine(datasetDirectory, "file-not-directory");
        File.WriteAllText(invalidPath, "x");
        fixture.Settings.Set(SettingsKeys.DatasetExportPath, invalidPath);
        var pendingRequestId = await SendAsync(fixture, clientKey);
        await WaitUntilAsync(() => fixture.Log.Query(new LogQuery()).Any(entry =>
            entry.Message.Contains("open daily file", StringComparison.Ordinal)));

        await fixture.Coordinator.CutoverAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.ActivateAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(HandoffLifecycleState.RecoveryRequired, fixture.Coordinator.Current!.State);
        Assert.Contains("RecoveryRequired", await File.ReadAllTextAsync(fixture.HandoffJournalPath));
        Assert.Equal(0, newUpstream.Calls);

        fixture.Settings.Set(SettingsKeys.DatasetExportPath, datasetDirectory);
        await fixture.Coordinator.RollbackAsync();
        var afterRollbackRequestId = await SendAsync(fixture, clientKey);
        await DatasetEvidenceReader.WaitForSingleRecordAsync(datasetDirectory, pendingRequestId,
            TimeSpan.FromSeconds(10));
        await DatasetEvidenceReader.WaitForSingleRecordAsync(datasetDirectory, afterRollbackRequestId,
            TimeSpan.FromSeconds(10));

        Assert.Equal(3, oldUpstream.Calls);
        Assert.Equal(0, newUpstream.Calls);
        Assert.Equal(3, DatasetEvidenceReader.CountRecords(datasetDirectory));
    }

    [Fact]
    public async Task Activate_HangingDrainDataset_TimesOutWithRecoveryBeforeNewDispatch()
    {
        var oldUpstream = new GatedUpstream(validChatResponse: true);
        var newUpstream = new GatedUpstream(validChatResponse: true);
        await using var fixture = new Processes.HandoffProcessFixture(oldUpstream, newUpstream,
            barrierTimeout: TimeSpan.FromMilliseconds(50), datasetSink: new HangingDrainSink());
        await fixture.StartAsync();

        await fixture.Coordinator.CutoverAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.ActivateAsync().WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.Equal(HandoffLifecycleState.RecoveryRequired, fixture.Coordinator.Current!.State);
        Assert.Equal(0, newUpstream.Calls);

        await Assert.ThrowsAsync<Grpc.Core.RpcException>(() =>
            fixture.Coordinator.RollbackAsync().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(HandoffLifecycleState.RecoveryRequired, fixture.Coordinator.Current!.State);
        Assert.NotEqual(fixture.OldGenerationId, fixture.Registry.Ingress.Id);
        Assert.Equal(0, newUpstream.Calls);
    }

    [Fact]
    public async Task Activate_CancellationDuringDatasetDrain_DoesNotCommit()
    {
        await using var fixture = new Processes.HandoffProcessFixture(
            new GatedUpstream(validChatResponse: true), new GatedUpstream(validChatResponse: true),
            datasetSink: new HangingDrainSink());
        await fixture.StartAsync();
        await fixture.Coordinator.CutoverAsync();
        using var cancellation = new CancellationTokenSource();
        var activation = fixture.Coordinator.ActivateAsync(cancellation.Token);
        await WaitUntilAsync(() => fixture.Coordinator.Current!.State == HandoffLifecycleState.Activating);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            activation.WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.Null(fixture.Coordinator.Current!.ActivationCommittedAt);
        Assert.NotEqual(HandoffLifecycleState.Committed, fixture.Coordinator.Current.State);
        Assert.Equal(0, fixture.NewUpstream.Calls);
    }

    [Fact]
    public async Task Activate_DatasetDrainBeforeNewWriter_PreservesBothRecordsWithoutSharingFailure()
    {
        var oldUpstream = new GatedUpstream(validChatResponse: true);
        var newUpstream = new GatedUpstream(validChatResponse: true);
        await using var fixture = new Processes.HandoffProcessFixture(oldUpstream, newUpstream);
        var datasetDirectory = NewTempDirectory("dataset-drain-success");
        fixture.Settings.Set(SettingsKeys.DatasetExportEnabled, true);
        fixture.Settings.Set(SettingsKeys.DatasetExportPath, datasetDirectory);
        await fixture.StartAsync();
        newUpstream.Release();
        var clientKey = await fixture.CreateClientKeyAsync();
        var firstRequestTask = SendAsync(fixture, clientKey);
        await oldUpstream.Entered.WaitAsync(TimeSpan.FromSeconds(10));

        await fixture.Coordinator.CutoverAsync();
        var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.ActivateAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("quiescence", blocked.Message, StringComparison.Ordinal);
        Assert.False(firstRequestTask.IsCompleted);
        Assert.Equal(0, newUpstream.Calls);

        oldUpstream.Release();
        var firstRequestId = await firstRequestTask;
        await fixture.Coordinator.ActivateAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var activationCompletedUtc = DateTime.UtcNow;
        _ = DatasetEvidenceReader.ReadSingleRecord(datasetDirectory, firstRequestId);
        var datasetLastWriteUtc = File.GetLastWriteTimeUtc(
            Path.Combine(datasetDirectory, DatasetPaths.FileName(DateOnly.FromDateTime(DateTime.UtcNow))));
        Assert.True(datasetLastWriteUtc <= activationCompletedUtc,
            $"Dataset write must precede activation. Write={datasetLastWriteUtc:O}; Activation={activationCompletedUtc:O}");
        var secondRequestId = await SendAsync(fixture, clientKey);
        await DatasetEvidenceReader.WaitForSingleRecordAsync(datasetDirectory, secondRequestId,
            TimeSpan.FromSeconds(10));

        Assert.Equal(1, oldUpstream.Calls);
        Assert.Equal(1, newUpstream.Calls);
        Assert.Equal(2, DatasetEvidenceReader.CountRecords(datasetDirectory));
    }

    private sealed class HangingDrainSink : IDatasetSink
    {
        private readonly TaskCompletionSource<bool> _never = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _drainStarted;
        public event Action Changed { add { } remove { } }
        public DatasetStats Stats => new(0, 0, 0, 0, 0, 0, 0, 0, null);
        public bool HasPendingWork => true;
        public void Capture(DatasetCapture capture) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public ValueTask<bool> DrainForHandoffAsync()
        {
            _drainStarted = true;
            return new ValueTask<bool>(_never.Task);
        }
        public ValueTask<bool> ResumeAfterHandoffAsync() => ValueTask.FromResult(!_drainStarted);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Dataset log condition was not met.");
            await Task.Delay(25);
        }
    }

    private static async Task<string> SendAsync(Processes.HandoffProcessFixture fixture, string clientKey)
    {
        using var content = new StringContent(
            "{\"model\":\"m1\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]}",
            Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = content };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", clientKey);
        using var response = await fixture.Client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.GetValues("X-Request-Id").Single();
    }

    private static string NewTempDirectory(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), $"rb-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
