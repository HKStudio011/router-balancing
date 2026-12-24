using System.Diagnostics;
using System.IO.Compression;
using RouterBalancing.Core.Update;

namespace router_balancing_test.Update;

/// <summary>Released-process fixture chỉ dùng temp roots và cleanup các PID đã track.</summary>
internal sealed class LegacyReleasedFixture : IDisposable
{
    private readonly List<Process> _processes = [];
    private readonly bool _deleteOnDispose;
    private readonly bool _separatePersistentData;
    private bool _disposed;

    public LegacyReleasedFixture(string? root = null, bool deleteOnDispose = true,
        bool separatePersistentData = false)
    {
        _deleteOnDispose = deleteOnDispose;
        _separatePersistentData = separatePersistentData;
        Root = EnsureTemporaryRoot(root ?? Path.Combine(Path.GetTempPath(), "rb-released-" + Guid.NewGuid().ToString("N")));
        InstallRoot = Path.Combine(Root, "install");
        StateDirectory = Path.Combine(Root, "state");
        // v1.12.4 released không đọc ROUTER_BALANCING_DATA_DIRECTORY và định vị data theo
        // GetFolderPath(ApplicationData): runtime env-appdata trả APPDATA nguyên văn, còn một
        // số runtime trong bundle fallback sang USERPROFILE\AppData\Roaming. Trỏ cả hai env về
        // cùng một cây để PersistentDataDirectory là bất biến theo chế độ resolution.
        UserHomeDirectory = Path.Combine(Root, "uphome");
        AppDataDirectory = Path.Combine(UserHomeDirectory, "AppData", "Roaming");
        LocalAppDataDirectory = Path.Combine(UserHomeDirectory, "AppData", "Local");
        PersistentDataDirectory = separatePersistentData
            ? Path.Combine(AppDataDirectory, "router-balancing")
            : StateDirectory;
        Directory.CreateDirectory(InstallRoot);
        Directory.CreateDirectory(StateDirectory);
        Directory.CreateDirectory(UserHomeDirectory);
        Directory.CreateDirectory(AppDataDirectory);
        Directory.CreateDirectory(LocalAppDataDirectory);
    }

    public string Root { get; }
    public string InstallRoot { get; }
    public string StateDirectory { get; }
    public string UserHomeDirectory { get; }
    public string AppDataDirectory { get; }
    public string LocalAppDataDirectory { get; }
    public string PersistentDataDirectory { get; }

    public ProcessStartInfo CreateProcess(string fileName, bool captureOutput = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var start = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = InstallRoot,
            UseShellExecute = false,
            // GUI process có thể block khi pipe redirect đầy; chỉ capture khi caller thực sự drain.
            RedirectStandardOutput = captureOutput,
            RedirectStandardError = captureOutput,
        };
        start.Environment["APPDATA"] = AppDataDirectory;
        start.Environment["LOCALAPPDATA"] = LocalAppDataDirectory;
        start.Environment["USERPROFILE"] = UserHomeDirectory;
        start.Environment["HOME"] = UserHomeDirectory;
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = PersistentDataDirectory;
        if (_separatePersistentData)
            start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = StateDirectory;
        return start;
    }

    public void Track(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _processes.Add(process);
    }

    private void DiscoverProcessesUnderRoot()
    {
        var prefix = Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var knownIds = new HashSet<int>();
        foreach (var tracked in _processes)
        {
            try
            {
                knownIds.Add(tracked.Id);
            }
            catch (InvalidOperationException)
            {
                // Tracked Process đã dispose không còn Id; vòng cleanup phía sau sẽ bỏ qua nó.
            }
        }
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (path?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true
                    && knownIds.Add(process.Id))
                {
                    _processes.Add(process);
                }
                else
                {
                    process.Dispose();
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
                or System.ComponentModel.Win32Exception)
            {
                process.Dispose();
            }
        }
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
        DiscoverProcessesUnderRoot();
        foreach (var process in _processes)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    if (!process.WaitForExit(30_000))
                    {
                        // Orphan (crashpad/WebView2) có thể detach khỏi tree; cleanup không được
                        // ném lỗi để mask kết quả product — giai đoạn xóa lo phần locked files.
                    }
                }
                process.Dispose();
            }
            catch (InvalidOperationException) { }
        }
        if (!_deleteOnDispose) return;
        // Orphan WebView2/crashpad có thể sống hơn 5s và giữ file trong state; Dispose không
        // được ném lỗi để mask kết quả product — lần thất bại cuối giữ nguyên thư mục cho diagnostics.
        for (var attempt = 0; attempt < 40 && Directory.Exists(Root); attempt++)
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 39) break;
                // Windows runtime/AV handles có thể nhả chậm sau exact-PID stop; retry có giới hạn.
                Thread.Sleep(250);
            }
        }
    }

    internal static async Task<string> EnsureReleasedV1124Async()
    {
        var cache = Path.Combine(Path.GetTempPath(), "rb-released-assets");
        Directory.CreateDirectory(cache);
        var zip = Path.Combine(cache, "router-balancing-v1.12.4-win.zip");
        var signature = zip + ".sig";
        if (!File.Exists(zip) || !File.Exists(signature))
        {
            var start = new ProcessStartInfo
            {
                FileName = "gh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in new[] { "release", "download", "v1.12.4", "--repo", "HKStudio011/router-balancing",
                "--pattern", "router-balancing-v1.12.4-win.zip*", "--dir", cache })
            {
                start.ArgumentList.Add(argument);
            }
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start gh.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Released fixture download failed: {await process.StandardError.ReadToEndAsync()}");
        }
        if (!PackageSignatureVerifier.Verify(zip, signature, PackageSignatureVerifier.ReleasePublicKeyBase64))
            throw new InvalidDataException("Released v1.12.4 fixture signature is invalid.");
        var extracted = Path.Combine(cache, "v1.12.4");
        if (!File.Exists(Path.Combine(extracted, "router-balancing.exe")))
        {
            if (Directory.Exists(extracted)) Directory.Delete(extracted, recursive: true);
            ZipFile.ExtractToDirectory(zip, extracted);
        }
        return extracted;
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
