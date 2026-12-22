using System.Diagnostics;
using RouterBalancing.Core.Update;
using RouterBalancing.Updater;

namespace router_balancing_test.Update;

public sealed class ComponentUpdateRunnerTests
{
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
    public async Task Supervisor_IncludedUpdaterTimeout_UsesSingleDeadline()
    {
        var start = new ProcessStartInfo { FileName = "pwsh", UseShellExecute = false };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("Start-Sleep -Seconds 30");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start timeout fixture.");
        try
        {
            var started = DateTime.UtcNow;
            await Assert.ThrowsAsync<TimeoutException>(() =>
                SupervisedUpdateRunner.WaitForIncludedExitAsync(process, TimeSpan.FromMilliseconds(50)));
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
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
    public void ShouldGrantRollbackGrace_WhenRollbackReportedAfterStart_ReturnsTrue()
    {
        var progress = new UpdateProgressReporter();
        progress.Report("ComponentUpdate", new { component = "App" });
        progress.Report("Rollback", new { component = "App" });
        var startedUtc = DateTime.UtcNow.AddSeconds(-5);

        Assert.True(SupervisedUpdateRunner.ShouldGrantRollbackGrace(progress, startedUtc));
    }

    [Fact]
    public void ShouldGrantRollbackGrace_WhenNoRollbackReported_ReturnsFalse()
    {
        var progress = new UpdateProgressReporter();
        progress.Report("ComponentUpdate", new { component = "Combined" });
        var startedUtc = DateTime.UtcNow.AddSeconds(-5);

        Assert.False(SupervisedUpdateRunner.ShouldGrantRollbackGrace(progress, startedUtc));
    }

    [Fact]
    public void ShouldGrantRollbackGrace_WhenStaleRollbackPrecedesStart_ReturnsFalse()
    {
        // Journal dùng chung giữa các update trong cùng data directory: Rollback của
        // update trước không được cấp grace cho updater hiện tại.
        var progress = new UpdateProgressReporter();
        progress.Report("Rollback", new { component = "App" });
        var startedUtc = DateTime.UtcNow.AddSeconds(5);

        Assert.False(SupervisedUpdateRunner.ShouldGrantRollbackGrace(progress, startedUtc));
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
