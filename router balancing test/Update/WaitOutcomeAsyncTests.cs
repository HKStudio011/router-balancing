namespace router_balancing_test.Update;

/// <summary>Unit test cho WaitOutcomeAsync: diagnostic bị lock không được che timeout và outcome thật.</summary>
public sealed class WaitOutcomeAsyncTests
{
    [Fact]
    public async Task WaitOutcomeAsync_WhenStateMismatch_ReportsObservedStateInTimeoutMessage()
    {
        var root = NewStateDirectory();
        try
        {
            // Evidence T032 run 1: outcome Committed nhưng gate đợi RolledBack;
            // message timeout phải nói rõ state đã observe thay vì để chờ mù 3 phút.
            await File.WriteAllTextAsync(Path.Combine(root, "legacy-bootstrap-result.json"),
                """{"state":"Committed","releaseId":"1.13.6","appProcessId":14776}""");

            var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
                LegacyReleasedUpdateAcceptanceTests.WaitOutcomeAsync(
                    root, "RolledBack", TimeSpan.FromSeconds(2)));

            Assert.Contains("Last observed state: Committed", ex.Message, StringComparison.Ordinal);
            Assert.Contains("expected: RolledBack", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            await DeleteRootAsync(root);
        }
    }

    [Fact]
    public async Task WaitOutcomeAsync_WhenDiagnosticFileLocked_KeepsTimeoutAndReadableDiagnostics()
    {
        var root = NewStateDirectory();
        try
        {
            // Evidence T032 run 1: WebView2 giữ lock 000003.log; đọc diagnostic đã ném
            // IOException che mất TimeoutException thật.
            var lockedLog = Path.Combine(root, "webview2", "EBWebView", "Default", "Extension Rules", "000003.log");
            Directory.CreateDirectory(Path.GetDirectoryName(lockedLog)!);
            await File.WriteAllTextAsync(lockedLog, "leveldb payload");
            await File.WriteAllTextAsync(Path.Combine(root, "legacy-updater-direct.log"), "ExitCode=0");

            using (new FileStream(lockedLog, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
                    LegacyReleasedUpdateAcceptanceTests.WaitOutcomeAsync(root, null, TimeSpan.FromSeconds(2)));

                Assert.Contains("ExitCode=0", ex.Message, StringComparison.Ordinal);
                Assert.Contains("000003.log", ex.Message, StringComparison.Ordinal);
                Assert.Contains("unreadable", ex.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            await DeleteRootAsync(root);
        }
    }

    private static string NewStateDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "rb-wait-outcome-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static async Task DeleteRootAsync(string root)
    {
        // Handle Windows/AV có thể nhả chậm sau khi dispose; retry có giới hạn như fixture cleanup.
        for (var attempt = 0; attempt < 5 && Directory.Exists(root); attempt++)
        {
            try
            {
                Directory.Delete(root, recursive: true);
                return;
            }
            catch (IOException)
            {
                await Task.Delay(200);
            }
        }
    }
}