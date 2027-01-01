using System.Diagnostics;
using System.Text.Json;
using RouterBalancing.Core.Update;
using RouterBalancing.Updater;

namespace router_balancing_test.Update;

public sealed class ComponentUpdateRunnerTests
{
    [Fact]
    public async Task ComponentUpdateRunner_PreflightFailure_BeforeAnyMutation_ReportsNoMutationExitCode()
    {
        // Zip không tồn tại → Prepare fail trước mọi mutation (không backup, không commit).
        // Exit code phải nói rõ "không có gì để rollback" để supervisor KHÔNG giết
        // App/Owner/Keeper đang chạy bình thường với payload cũ.
        var root = Directory.CreateTempSubdirectory("rb-runner-preflight-");
        try
        {
            var roleDirectory = Path.Combine(root.FullName, "role");
            var payloadRoot = Path.Combine(root.FullName, "payload");
            Directory.CreateDirectory(roleDirectory);
            Directory.CreateDirectory(payloadRoot);

            var exit = await ComponentUpdateRunner.RunAsync([
                "--component",
                "--owner-role-directory", roleDirectory,
                "--current-payload-root", payloadRoot,
                "--zip", Path.Combine(root.FullName, "missing.zip"),
                "--signature", Path.Combine(root.FullName, "missing.zip.sig"),
                "--public-key", "test-key",
                "--release-id", "1.14.0",
                "--staging-root", Path.Combine(root.FullName, "staging"),
            ]);

            Assert.Equal(ComponentUpdateRunner.NoMutationFailureExitCode, exit);
            var result = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(roleDirectory, "component-update-result.json")));
            Assert.Equal("RecoveryRequired", result.RootElement.GetProperty("state").GetString());
            Assert.False(string.IsNullOrWhiteSpace(result.RootElement.GetProperty("error").GetString()));
            // Không có mutation nào được tạo ra trong lúc preflight fail.
            Assert.Empty(Directory.GetDirectories(root.FullName, ".rb-*"));
        }
        finally
        {
            if (Directory.Exists(root.FullName)) root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(2, true, true)]
    [InlineData(1, true, false)]
    [InlineData(0, true, false)]
    [InlineData(2, false, false)]
    public void IsNoMutationFailure_OnlyComponentPreflightExitSkipsRecovery(
        int exitCode, bool componentMode, bool expected)
    {
        Assert.Equal(expected, SupervisedUpdateRunner.IsNoMutationFailure(exitCode, componentMode));
    }

    [Fact]
    public void Updater_ComponentEntrypoint_IsWiredThroughSupervisor()
    {
        var root = FindRepoRoot();
        var program = File.ReadAllText(Path.Combine(root, "RouterBalancing.Updater", "Program.cs"));
        var supervisor = File.ReadAllText(Path.Combine(root, "RouterBalancing.Updater", "SupervisedUpdateRunner.cs"));

        Assert.Contains("args[0] == \"--component\"", program);
        Assert.Contains("ComponentUpdateRunner.RunAsync", program);
        Assert.Contains("\"--component\"", supervisor);
        Assert.Contains("\"--prepared-root\"", supervisor);
        Assert.Contains("\"--current-payload-root\"", supervisor);
    }

    [Fact]
    public async Task WaitForIncludedExit_ProgressEventsExtendDeadline()
    {
        var root = Directory.CreateTempSubdirectory("rb-supervisor-idle-");
        var journal = Path.Combine(root.FullName, "update-progress.jsonl");
        Process? process = null;
        try
        {
            // Process thật ghi JSONL thật; chu kỳ 500ms để test không phụ thuộc fake reporter.
            var script = "$journal = '" + journal.Replace("'", "''") + "'; " +
                "for ($i = 0; $i -lt 18; $i++) { " +
                "$line = @{ at = [DateTime]::UtcNow.ToString('O'); phase = \"Progress$i\" } | ConvertTo-Json -Compress; " +
                "Add-Content -Path $journal -Value $line -Encoding utf8; " +
                "Start-Sleep -Milliseconds 500 }";
            var startedUtc = DateTime.UtcNow;
            process = StartPowerShell(script);
            // pwsh cold start có thể chậm khi suite chạy song song; chờ event đầu tiên để
            // idle timer không tính cả thời gian khởi động process fixture.
            await WaitForFirstJournalLineAsync(journal);
            var progress = new UpdateProgressReporter(journal);

            await SupervisedUpdateRunner.WaitForIncludedExitAsync(
                process, progress, startedUtc, TimeSpan.FromSeconds(2));

            Assert.True(process.HasExited);
            Assert.True(progress.Events.Count(entry => entry.Phase.StartsWith("Progress", StringComparison.Ordinal)) >= 16);
        }
        finally
        {
            if (process is { HasExited: false }) process.Kill();
            process?.Dispose();
            if (Directory.Exists(root.FullName)) root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WaitForIncludedExit_SilenceTimesOut()
    {
        var root = Directory.CreateTempSubdirectory("rb-supervisor-silence-");
        var journal = Path.Combine(root.FullName, "update-progress.jsonl");
        Process? process = null;
        try
        {
            var script = "$journal = '" + journal.Replace("'", "''") + "'; " +
                "$line = @{ at = [DateTime]::UtcNow.ToString('O'); phase = 'Started' } | ConvertTo-Json -Compress; " +
                "Add-Content -Path $journal -Value $line -Encoding utf8; " +
                "Start-Sleep -Seconds 30";
            var startedUtc = DateTime.UtcNow;
            process = StartPowerShell(script);
            await WaitForFirstJournalLineAsync(journal);
            var progress = new UpdateProgressReporter(journal);
            var started = DateTime.UtcNow;

            await Assert.ThrowsAsync<TimeoutException>(() =>
                SupervisedUpdateRunner.WaitForIncludedExitAsync(
                    process, progress, startedUtc, TimeSpan.FromSeconds(2)));

            var elapsed = DateTime.UtcNow - started;
            Assert.True(elapsed >= TimeSpan.FromSeconds(2), $"Timed out too early: {elapsed}.");
            Assert.True(elapsed < TimeSpan.FromSeconds(6), $"Did not time out near idle window: {elapsed}.");
        }
        finally
        {
            if (process is { HasExited: false }) process.Kill();
            process?.Dispose();
            if (Directory.Exists(root.FullName)) root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WaitForIncludedExit_IgnoresStaleEvents()
    {
        var root = Directory.CreateTempSubdirectory("rb-supervisor-stale-");
        var journal = Path.Combine(root.FullName, "update-progress.jsonl");
        Process? process = null;
        try
        {
            var staleProgress = new UpdateProgressReporter(journal);
            staleProgress.Report("Rollback", new { component = "App" });
            var script = "$journal = '" + journal.Replace("'", "''") + "'; " +
                "Start-Sleep -Seconds 30";
            // Event cũ nằm trước startedUtc: journal dùng chung không được cấp grace cho update hiện tại.
            var startedUtc = DateTime.UtcNow.AddMilliseconds(50);
            process = StartPowerShell(script);
            var progress = new UpdateProgressReporter(journal);

            await Assert.ThrowsAsync<TimeoutException>(() =>
                SupervisedUpdateRunner.WaitForIncludedExitAsync(
                    process, progress, startedUtc, TimeSpan.FromSeconds(1)));
        }
        finally
        {
            if (process is { HasExited: false }) process.Kill();
            process?.Dispose();
            if (Directory.Exists(root.FullName)) root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SupervisorStaging_ActivePackageProcess_IsRetainedUntilExit()
    {
        var root = Directory.CreateTempSubdirectory("rb-supervisor-staging-");
        var activePackage = Directory.CreateDirectory(Path.Combine(root.FullName, "package-active")).FullName;
        var idlePackage = Directory.CreateDirectory(Path.Combine(root.FullName, "package-idle")).FullName;
        var keeper = Directory.CreateDirectory(Path.Combine(activePackage, "Keeper")).FullName;
        var executable = Path.Combine(keeper, "RouterBalancing.Keeper.exe");
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "PING.EXE"), executable);
        var process = Process.Start(new ProcessStartInfo(executable, "-t 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Cannot start staging fixture.");
        try
        {
            SupervisedUpdateRunner.CleanupSupervisorStagingIfExited(null, activePackage);
            Assert.True(Directory.Exists(activePackage));
            Assert.False(Directory.Exists(idlePackage));

            process.Kill();
            await process.WaitForExitAsync();
            SupervisedUpdateRunner.CleanupSupervisorStagingIfExited(null, activePackage);
            Assert.False(Directory.Exists(activePackage));
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            process.Dispose();
            if (Directory.Exists(root.FullName)) root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Updater_LongRunningGenerationPaths_ReportProgress()
    {
        var root = FindRepoRoot();
        var program = File.ReadAllText(Path.Combine(root, "RouterBalancing.Updater", "Program.cs"));
        var supervisor = File.ReadAllText(Path.Combine(root, "RouterBalancing.Updater", "SupervisedUpdateRunner.cs"));
        var combined = File.ReadAllText(Path.Combine(root, "RouterBalancing.Updater", "CombinedUpdateExecutor.cs"));

        // Generation mode không có component journal; các mốc dài phải ghi vào cùng update-progress.jsonl.
        Assert.Contains("UpdateProgressReporter.ForRoleDirectory(roleDirectory)", program);
        Assert.Contains("progress.Report(\"GenerationSignatureVerified\"", program);
        Assert.Contains("progress.Report(\"GenerationExtracted\"", program);
        Assert.Contains("progress.Report(\"GenerationCommitted\"", program);
        Assert.Contains("progress.Report(\"OwnerPreparation\"", program);
        Assert.Contains("_progress.Report(\"OwnerStep\"", combined);
        Assert.Contains("WaitForCommitAsync(string roleDirectory, UpdateProgressReporter progress)", supervisor);
        Assert.Contains("progress.Report(\"Readiness\", new { component = \"Keeper\" })", supervisor);
    }

    private static async Task WaitForFirstJournalLineAsync(string journal)
    {
        var started = DateTime.UtcNow;
        while (DateTime.UtcNow - started < TimeSpan.FromSeconds(10))
        {
            try
            {
                if (File.Exists(journal))
                {
                    await using var stream = new FileStream(journal, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    if (await reader.ReadLineAsync() is not null) return;
                }
            }
            catch (IOException)
            {
                // Fixture có thể đang ghi dở dòng đầu tiên; thử lại thay vì fail test.
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("Progress journal fixture did not write its first event.");
    }

    private static Process StartPowerShell(string command)
    {
        var start = new ProcessStartInfo
        {
            FileName = "pwsh",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(command);
        return Process.Start(start) ?? throw new InvalidOperationException("Cannot start pwsh fixture.");
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null
               && !File.Exists(Path.Combine(directory.FullName, "router-balancing.slnx")))
        {
            directory = directory.Parent;
        }
        return directory?.FullName
            ?? throw new InvalidOperationException("Cannot locate router-balancing.slnx.");
    }
}
