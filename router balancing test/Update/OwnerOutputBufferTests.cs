using System.Diagnostics;
using RouterBalancing.Updater;

namespace router_balancing_test.Update;

public sealed class OwnerOutputBufferTests
{
    [Fact]
    public async Task Snapshot_DescendantKeepsPipesOpen_DoesNotWaitForEof()
    {
        var start = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("start /b pwsh -NoProfile -Command Start-Sleep -Seconds 30 & echo parent-done & exit");
        using var process = Process.Start(start)!;
        using var buffer = new OwnerOutputBuffer(process);
        while (!process.HasExited) await Task.Delay(50);

        var snapshot = string.Empty;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            snapshot = buffer.Snapshot();
            if (snapshot.Contains("parent-done", StringComparison.Ordinal)) break;
            await Task.Delay(50);
        }
        Assert.Contains("parent-done", snapshot);
    }
}
