using System.Diagnostics;

namespace RouterBalancing.Updater;

/// <summary>Cleanup giới hạn trong direct shadow copy của updater; không bao giờ suy ra install root từ BaseDirectory.</summary>
internal static class UpdaterShadowCleanup
{
    internal static bool Cleanup(string selfDirectory, string appDirectory, Action<string>? log = null) =>
        Cleanup(selfDirectory, appDirectory,
            Path.Combine(Path.GetTempPath(), "RouterBalancing_Updater"),
            Environment.ProcessPath ?? string.Empty, log);

    internal static bool Cleanup(string selfDirectory, string appDirectory, string shadowRoot,
        string processPath, Action<string>? log = null, int? ownerProcessId = null,
        long? ownerStartedUtcTicks = null)
    {
        var self = Normalize(selfDirectory);
        var app = string.IsNullOrWhiteSpace(appDirectory) ? null : Normalize(appDirectory);
        var root = Normalize(shadowRoot);
        if (!IsDirectChild(root, self)
            || (app is not null && (IsSameOrDescendant(self, app) || IsSameOrDescendant(app, self))))
            return false;

        try
        {
            // Junction/symlink có thể làm path hợp lệ về text nhưng trỏ cleanup vào install root.
            if (IsReparsePoint(self) || IsReparsePoint(root)) return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Updater shadow cleanup could not validate its path: {ex.Message}");
            return false;
        }

        var updaterName = Path.GetFileName(processPath);
        foreach (var file in Directory.EnumerateFiles(self))
        {
            try
            {
                if (string.Equals(Path.GetFileName(file), updaterName, StringComparison.OrdinalIgnoreCase))
                    File.Move(file, file + ".old", overwrite: true);
                else
                    File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Cleanup không làm thay đổi update outcome, nhưng failure phải có diagnostics.
                log?.Invoke($"Updater shadow cleanup could not remove {Path.GetFileName(file)}: {ex.Message}");
            }
        }
        return ScheduleDirectoryRemoval(self, ownerProcessId ?? Environment.ProcessId,
            ownerStartedUtcTicks ?? Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks, log);
    }

    private static bool ScheduleDirectoryRemoval(string directory, int ownerProcessId,
        long ownerStartedUtcTicks, Action<string>? log)
    {
        try
        {
            var escaped = directory.Replace("'", "''");
            var command = $"while ($owner = Get-Process -Id {ownerProcessId} -ErrorAction SilentlyContinue) " +
                $"{{ if ($owner.StartTime.ToUniversalTime().Ticks -ne {ownerStartedUtcTicks}) {{ break }}; " +
                "Start-Sleep -Milliseconds 200 }; " +
                $"if (Test-Path -LiteralPath '{escaped}') " +
                $"{{ Remove-Item -LiteralPath '{escaped}' -Recurse -Force }}";
            _ = Process.Start(new ProcessStartInfo
            {
                FileName = "pwsh",
                Arguments = $"-NoProfile -Command \"{command}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"Updater shadow cleanup could not schedule directory removal: {ex.Message}");
            return false;
        }
    }

    private static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsDirectChild(string root, string candidate)
    {
        var parent = Directory.GetParent(candidate);
        return parent is not null && PathsEqual(root, parent.FullName);
    }

    private static bool IsSameOrDescendant(string parent, string candidate)
    {
        if (PathsEqual(parent, candidate)) return true;
        var prefix = Path.EndsInDirectorySeparator(parent)
            ? parent
            : parent + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
