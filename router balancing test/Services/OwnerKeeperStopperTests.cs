using System.Diagnostics;
using router_balancing.Services;

namespace router_balancing_test.Services;

/// <summary>
/// Quit từ tray/X-exit phải dừng cả Owner và Keeper — hiện tại app chỉ dừng proxy
/// nên Owner/Keeper thành process mồ côi sống suốt phiên. Helper phải kill mọi
/// process chạy từ install root (trừ chính app), và NHƯNG BỎ QUA khi update đang
/// chạy (bundled updater --supervise tự phối hợp swap Owner/Keeper — kill sớm
/// phá handoff).
/// </summary>
public sealed class OwnerKeeperStopperTests
{
    private static (string Root, Process Process) StartDummyUnderRoot(string subDir, string exeName)
    {
        var root = Path.Combine(Path.GetTempPath(), $"rb-stop-root-{Guid.NewGuid():N}");
        var dir = Path.Combine(root, subDir);
        Directory.CreateDirectory(dir);
        var exePath = Path.Combine(dir, exeName);
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "PING.EXE"), exePath);
        var process = Process.Start(new ProcessStartInfo(exePath, "-n 100 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Không start được dummy process.");
        return (root, process);
    }

    private static bool StillRunning(Process process)
    {
        try { return !process.HasExited; }
        catch { return true; }
    }

    [Fact]
    public void Quit_ManagedByApp_KillsProcessesUnderInstallRoot()
    {
        var (root, process) = StartDummyUnderRoot("Owner", "RouterBalancing.SocketOwner.exe");
        try
        {
            Assert.True(StillRunning(process), "Dummy process phải sống trước khi stop.");
            OwnerKeeperStopper.StopProcessesUnderInstallRoot(root, selfProcessId: -1,
                managedByUpdater: false, log: null);
            Assert.True(process.WaitForExit(5_000), "Process dưới install root phải bị dừng khi quit.");
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            process.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Quit_DuringUpdate_ManagedByUpdater_SkipsProcesses()
    {
        var (root, process) = StartDummyUnderRoot("Owner", "RouterBalancing.SocketOwner.exe");
        try
        {
            OwnerKeeperStopper.StopProcessesUnderInstallRoot(root, selfProcessId: -1,
                managedByUpdater: true, log: null);
            Assert.False(process.WaitForExit(2_000), "Updater đang quản Owner/Keeper — quit của app không được kill.");
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            process.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
