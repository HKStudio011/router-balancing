using System.Diagnostics;

namespace router_balancing_test.Update;

/// <summary>Released-process fixture chỉ dùng temp roots và cleanup các PID đã track.</summary>
internal sealed class LegacyReleasedFixture : IDisposable
{
    private readonly List<Process> _processes = [];
    private bool _disposed;

    public LegacyReleasedFixture(string? root = null)
    {
        Root = EnsureTemporaryRoot(root ?? Path.Combine(Path.GetTempPath(), "rb-released-" + Guid.NewGuid().ToString("N")));
        InstallRoot = Path.Combine(Root, "install");
        StateDirectory = Path.Combine(Root, "state");
        AppDataDirectory = Path.Combine(Root, "appdata");
        LocalAppDataDirectory = Path.Combine(Root, "localappdata");
        Directory.CreateDirectory(InstallRoot);
        Directory.CreateDirectory(StateDirectory);
        Directory.CreateDirectory(AppDataDirectory);
        Directory.CreateDirectory(LocalAppDataDirectory);
    }

    public string Root { get; }
    public string InstallRoot { get; }
    public string StateDirectory { get; }
    public string AppDataDirectory { get; }
    public string LocalAppDataDirectory { get; }

    public ProcessStartInfo CreateProcess(string fileName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var start = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = InstallRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["APPDATA"] = AppDataDirectory;
        start.Environment["LOCALAPPDATA"] = LocalAppDataDirectory;
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = StateDirectory;
        return start;
    }

    public void Track(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _processes.Add(process);
    }

    public static string RequireReleasedFile(string root, string relativePath)
    {
        var safeRoot = EnsureTemporaryRoot(root);
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new InvalidDataException("Released fixture path is invalid.");
        var full = Path.GetFullPath(Path.Combine(safeRoot, relativePath));
        var prefix = safeRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            throw new InvalidDataException("Released fixture file is missing or outside the fixture root.");
        return full;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var process in _processes)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
                process.Dispose();
            }
            catch (InvalidOperationException) { }
        }
        for (var attempt = 0; attempt < 20 && Directory.Exists(Root); attempt++)
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception ex) when (ex is (IOException or UnauthorizedAccessException) && attempt < 19)
            {
                // Windows runtime/AV handles có thể nhả chậm sau exact-PID stop; retry có giới hạn.
                Thread.Sleep(250);
            }
        }
    }

    private static string EnsureTemporaryRoot(string path)
    {
        var full = Path.GetFullPath(path);
        var temp = Path.GetFullPath(Path.GetTempPath());
        var prefix = temp.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (string.Equals(full, temp.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase)
            || !full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Released acceptance must use an isolated temporary root.");
        return full;
    }
}
