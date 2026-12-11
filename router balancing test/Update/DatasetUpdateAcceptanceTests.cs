using System.Diagnostics;
using System.Text.Json;
using RouterBalancing.Core.Dataset;
using RouterBalancing.LegacyMigrationBootstrap;
using static router_balancing_test.Update.LegacyReleasedUpdateAcceptanceTests;

namespace router_balancing_test.Update;

/// <summary>Dataset Export qua legacy update và second launch, dùng released binaries.</summary>
public sealed class DatasetUpdateAcceptanceTests
{
    [Fact(Explicit = true)]
    public async Task DatasetExport_BeforeDuringAndAfterUpdate_IsPreservedExactlyOnce()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Dataset update acceptance requires Windows.");
        var package = Path.GetFullPath(Environment.GetEnvironmentVariable("ROUTER_BALANCING_COMPONENT_LEGACY_PACKAGE")
            ?? throw new InvalidOperationException("A legacy update package is required."));
        var updatePublicKey = Environment.GetEnvironmentVariable("ROUTER_BALANCING_ACCEPTANCE_UPDATE_PUBLIC_KEY")
            ?? throw new InvalidOperationException("The ephemeral update public key is required.");
        using var fixture = new ComponentUpdateFixture();
        var datasetDirectory = Path.Combine(fixture.Root, "dataset");
        // Released v1.12.4 không hỗ trợ data-directory override; persistent DB phải giữ nguyên chỗ này qua update.
        var persistentDataDirectory = fixture.PersistentDataDirectory;
        await using var provider = new FakeLlmProvider();
        await provider.StartAsync();
        try
        {
            var legacyBinaries = await LegacyReleasedFixture.EnsureReleasedV1124Async();
            CopyDirectory(legacyBinaries, fixture.InstallRoot);
            var legacyStart = fixture.CreateProcess(Path.Combine(fixture.InstallRoot, "router-balancing.exe"));
            using var legacy = Process.Start(legacyStart)
                ?? throw new InvalidOperationException("Cannot start released v1.12.4.");
            fixture.Track(legacy);
            await LegacyProcessReadiness.WaitAsync(legacy, TimeSpan.FromSeconds(30),
                TestContext.Current.CancellationToken);
            var clientKey = await ComponentRequestProbe.SeedAsync(persistentDataDirectory, datasetDirectory, provider,
                TestContext.Current.CancellationToken);
            await StopProcessAsync(legacy.Id);

            // v1.12.4 cache AppSettings lúc startup; restart sau seed mới phản ánh Dataset Export thật của user.
            var seededStart = fixture.CreateProcess(Path.Combine(fixture.InstallRoot, "router-balancing.exe"));
            using var seededLegacy = Process.Start(seededStart)
                ?? throw new InvalidOperationException("Cannot restart released v1.12.4 after seeding settings.");
            fixture.Track(seededLegacy);
            await LegacyProcessReadiness.WaitAsync(seededLegacy, TimeSpan.FromSeconds(30),
                TestContext.Current.CancellationToken);
            var legacyPort = Assert.Single(LegacyProcessReadiness.GetListeningPorts(seededLegacy.Id));
            var before = await ComponentRequestProbe.SendAsync(persistentDataDirectory, legacyPort,
                datasetDirectory, provider, TestContext.Current.CancellationToken, "PROMPT_BEFORE_UPDATE", clientKey);

            // Giữ một request thật ở upstream trong lúc updater/handoff/retire chạy. Updater không
            // được hoàn tất trước response và dataset record của request này đã drain.
            provider.HoldResponses();
            var duringTask = ComponentRequestProbe.SendAsync(persistentDataDirectory, legacyPort,
                datasetDirectory, provider, TestContext.Current.CancellationToken, "PROMPT_DURING_UPDATE", clientKey);
            await provider.WaitForRequestCountAsync(2, TimeSpan.FromSeconds(15),
                TestContext.Current.CancellationToken);
            var publicPort = FreePort();
            var updaterTask = RunLegacyUpdaterAsync(fixture.Released, updatePublicKey,
                legacyBinaries, package, publicPort, copyLegacyToInstall: false);
            var migrationStateAtRelease = await WaitForLegacyOwnerBoundaryAsync(fixture.InstallRoot,
                TestContext.Current.CancellationToken);
            Assert.False(duringTask.IsCompleted, "The in-flight response completed before the migration boundary.");
            Assert.False(seededLegacy.HasExited, "Legacy retired before the in-flight response was released.");
            Assert.False(updaterTask.IsCompleted, "Updater completed before the in-flight response was released.");
            provider.ReleaseResponses();
            var during = await duringTask;
            var updaterExit = await updaterTask;
            Assert.Equal(0, updaterExit);
            await seededLegacy.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var oldProcessExitUtc = seededLegacy.ExitTime.ToUniversalTime();
            var datasetLastWriteUtc = File.GetLastWriteTimeUtc(
                Path.Combine(datasetDirectory, DatasetPaths.FileName(DateOnly.FromDateTime(DateTime.UtcNow))));
            Assert.True(datasetLastWriteUtc <= oldProcessExitUtc,
                $"Dataset write must precede old-process retirement. Write={datasetLastWriteUtc:O}; Exit={oldProcessExitUtc:O}");
            var committed = await WaitOutcomeAsync(fixture.StateDirectory);
            Assert.Equal("Committed", committed.State);
            Assert.True(committed.AppProcessId > 0);
            TrackRootProcesses(fixture.Released);
            await StopProcessAsync(committed.AppProcessId!.Value);
            await WaitForHealthAsync(publicPort);
            var after = await ComponentRequestProbe.SendAsync(persistentDataDirectory, publicPort,
                datasetDirectory, provider, TestContext.Current.CancellationToken, "PROMPT_AFTER_UPDATE", clientKey);

            var stableStart = fixture.CreateProcess(Path.Combine(fixture.InstallRoot, "router-balancing.exe"));
            stableStart.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = updatePublicKey;
            stableStart.Environment["ROUTER_BALANCING_LEGACY_MIGRATION_PORT"] = publicPort.ToString();
            using var stable = Process.Start(stableStart)
                ?? throw new InvalidOperationException("Cannot start stable bootstrapper.");
            fixture.Track(stable);
            await stable.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Equal(0, stable.ExitCode);
            var stableOutcome = await WaitOutcomeAsync(fixture.StateDirectory);
            Assert.Equal("Committed", stableOutcome.State);
            Assert.NotEqual(committed.AppProcessId, stableOutcome.AppProcessId);
            Assert.True(stableOutcome.AppProcessId > 0);
            TrackRootProcesses(fixture.Released);
            await StopProcessAsync(stableOutcome.AppProcessId!.Value);
            await WaitForHealthAsync(publicPort);
            var restarted = await ComponentRequestProbe.SendAsync(persistentDataDirectory, publicPort,
                datasetDirectory, provider, TestContext.Current.CancellationToken, "PROMPT_AFTER_RESTART", clientKey);

            Assert.Equal(4, DatasetEvidenceReader.CountRecords(datasetDirectory));
            var requestIds = new[] { before.RequestId, during.RequestId, after.RequestId, restarted.RequestId };
            Assert.Equal(4, requestIds.Distinct(StringComparer.Ordinal).Count());
            var expectedPrompts = new[] { "PROMPT_BEFORE_UPDATE", "PROMPT_DURING_UPDATE",
                "PROMPT_AFTER_UPDATE", "PROMPT_AFTER_RESTART" };
            for (var index = 0; index < requestIds.Length; index++)
            {
                var record = DatasetEvidenceReader.ReadSingleRecord(datasetDirectory, requestIds[index]);
                DatasetEvidenceReader.AssertPromptAndCompletion(record, expectedPrompts[index], provider.ResponseMarker);
            }
            fixture.WriteSummary("dataset-update", new Dictionary<string, object?>
            {
                ["state"] = "Passed",
                ["beforeRequestId"] = before.RequestId,
                ["duringRequestId"] = during.RequestId,
                ["afterRequestId"] = after.RequestId,
                ["restartedRequestId"] = restarted.RequestId,
                ["datasetRecordCount"] = DatasetEvidenceReader.CountRecords(datasetDirectory),
                ["migrationState"] = committed.State,
                ["requestsWithAppUiClosed"] = true,
                ["inFlightUpdateWindowObserved"] = true,
                ["migrationStateAtRelease"] = migrationStateAtRelease,
                ["datasetLastWriteUtc"] = datasetLastWriteUtc,
                ["oldProcessExitUtc"] = oldProcessExitUtc,
            });
        }
        catch (Exception ex)
        {
            fixture.WriteSummary("dataset-update", new Dictionary<string, object?>
            {
                ["state"] = "Failed",
                ["error"] = ex.ToString(),
            });
            throw;
        }
        finally
        {
            TrackRootProcesses(fixture.Released);
            fixture.CopyStateEvidence("dataset-update");
        }
    }

    private static async Task<string> WaitForLegacyOwnerBoundaryAsync(string installRoot,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(installRoot, "legacy-migration.json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        while (true)
        {
            try
            {
                if (File.Exists(path))
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var journal = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
                    var state = journal.RootElement.GetProperty("State").GetString();
                    if (state is "OwnerStarted" or "Completed") return state;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                // Journal được ghi nguyên file trong lúc migration; đọc lại trong cùng deadline.
            }
            await Task.Delay(25, timeout.Token);
        }
    }
}
