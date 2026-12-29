using System.Diagnostics;

namespace router_balancing.Services;

/// <summary>
/// Dừng các process nền (Owner/Keeper) chạy từ install root khi app thoát hẳn
/// (quit tray / X-exit). Update là ngoại lệ: bundled updater <c>--supervise</c>
/// tự phối hợp swap Owner/Keeper qua handoff — app kill Owner lúc đó sẽ phá
/// handoff → tham số <paramref name="managedByUpdater"/> bỏ qua việc kill.
/// </summary>
internal static class OwnerKeeperStopper
{
    /// <summary>
    /// Kill mọi process có exe dưới <paramref name="installRoot"/> (trừ chính app
    /// qua <paramref name="selfProcessId"/>). Kill entire process tree để Keeper
    /// (con của Owner) chết theo.
    /// </summary>
    public static void StopProcessesUnderInstallRoot(string installRoot, int selfProcessId,
        bool managedByUpdater, Action<string>? log)
    {
        if (managedByUpdater)
        {
            log?.Invoke("Quit during update — Owner/Keeper are managed by the updater; skipping stop.");
            return;
        }

        var prefix = installRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        foreach (var process in Process.GetProcesses())
        {
            if (process.Id == selfProcessId)
            {
                process.Dispose();
                continue;
            }

            string? module = null;
            try { module = process.MainModule?.FileName; }
            catch
            {
                // Process thoát giữa enumeration hoặc không đọc được module — bỏ qua.
            }

            if (string.IsNullOrEmpty(module)
                || !module.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                process.Dispose();
                continue;
            }

            var name = Path.GetFileName(module);
            try
            {
                process.Kill(entireProcessTree: true);
                log?.Invoke($"Stopped background process {process.Id} ({name}).");
            }
            catch (Exception ex) when (ex is InvalidOperationException
                or System.ComponentModel.Win32Exception)
            {
                log?.Invoke($"Could not stop background process {process.Id} ({name}): {ex.Message}");
            }
            finally
            {
                process.Dispose();
            }
        }
    }
}
