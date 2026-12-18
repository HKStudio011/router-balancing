using System.Diagnostics;
using RouterBalancing.LegacyMigrationBootstrap;

namespace router_balancing_test.Update;

public sealed class LegacyMigrationCleanupProcessTests
{
    [Fact]
    public async Task StopProcessesAsync_MultipleMatches_FailsBeforeKillingEitherProcess()
    {
        var root = Directory.CreateTempSubdirectory("rb-cleanup-processes-");
        var app = Directory.CreateDirectory(Path.Combine(root.FullName, "App")).FullName;
        var executable = Path.Combine(app, "router-balancing.exe");
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "PING.EXE"), executable);
        var first = Start(executable);
        var second = Start(executable);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                LegacyMigrationCleanup.StopProcessesAsync(root.FullName));

            Assert.False(first.HasExited);
            Assert.False(second.HasExited);
        }
        finally
        {
            Stop(first);
            Stop(second);
            first.Dispose();
            second.Dispose();
            root.Delete(recursive: true);
        }
    }

    private static Process Start(string executable) => Process.Start(new ProcessStartInfo(
        executable, "-t 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })
        ?? throw new InvalidOperationException("Cannot start cleanup fixture.");

    private static void Stop(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill();
            process.WaitForExit(5000);
        }
    }
}
