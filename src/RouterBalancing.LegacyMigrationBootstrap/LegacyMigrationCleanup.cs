using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Core.Update;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Chuyển nested migration sang current root bằng quarantine reversible và root readiness.</summary>
internal sealed class LegacyMigrationCleanup(
    string installRoot,
    string stateDirectory,
    IMigrationProcessRunner processRunner,
    Func<string, string, CancellationToken, Task>? writeManifestAsync = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
    private const string Quarantining = "Quarantining";
    private const string ReadyToDelete = "ReadyToDelete";
    private static readonly string[] MigrationPayload =
    [
        "Generations",
        "LegacyMigration",
        "LegacyBackup",
        "LegacyRecovery.ps1",
        "LegacyRecovery.cmd",
        "legacy-migration.json",
        "router-balancing-launcher.cmd",
        "start-current-generation.ps1",
        "bundle.json",
    ];

    private readonly string _installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
    private readonly List<MovedPayload> _moved = [];
    private string? _quarantine;
    private string? _runtimeQuarantine;
    private bool _started;
    private bool _stableManifestWritten;
    private string _phase = Quarantining;

    internal async Task<LegacyMigrationCleanupResult> CompleteAsync(string nestedReleaseId,
        CancellationToken cancellationToken)
    {
        var outer = ReadOuterManifest();
        var stable = CreateStableManifest(outer);
        ValidateBeforeChange(outer, stable);
        _started = true;
        var generation = GenerationBundleManifestLoader.SafePayloadPath(
            Path.Combine(_installRoot, "Generations"), nestedReleaseId);
        await StopProcessesAsync(generation);
        BeginCleanupJournal();
        _runtimeQuarantine = LegacyLaunchStateQuarantine.Quarantine(stateDirectory, path =>
        {
            _runtimeQuarantine = path;
            WriteCommitJournal();
        });
        QuarantineMigrationPayload();
        _stableManifestWritten = true;
        var write = writeManifestAsync ?? File.WriteAllTextAsync;
        await write(Path.Combine(_installRoot, "bundle.json"),
            JsonSerializer.Serialize(stable, JsonOptions), cancellationToken);
        ValidateCurrentPayload(stable.ReleaseId);
        var app = GenerationBundleManifestLoader.SafePayloadPath(_installRoot, "App/router-balancing.exe");
        var start = new ProcessStartInfo
        {
            FileName = app,
            WorkingDirectory = Path.GetDirectoryName(app)!,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] =
            Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY") is { Length: > 0 } persistent
                ? persistent : stateDirectory;
        start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = stateDirectory;
        var appPid = await processRunner.StartAppAndWaitAsync(start, cancellationToken);
        return new LegacyMigrationCleanupResult(appPid, stable.ReleaseId);
    }

    internal void MarkReadyToDelete()
    {
        _phase = ReadyToDelete;
        WriteCommitJournal();
    }

    internal Task CommitAsync()
    {
        if (_phase != ReadyToDelete)
            throw new InvalidOperationException("Root outcome has not committed; quarantine must be restored.");
        PreflightDelete(_quarantine);
        PreflightDelete(_runtimeQuarantine);
        DeleteRuntimeQuarantine();
        if (_quarantine is not null && Directory.Exists(_quarantine))
            Directory.Delete(_quarantine, recursive: true);
        File.Delete(CommitJournalPath(stateDirectory));
        _quarantine = null;
        return Task.CompletedTask;
    }

    internal static async Task RecoverPendingAsync(string installRoot, string stateDirectory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(CommitJournalPath(stateDirectory))) return;
        var journal = ReadCleanupJournal(stateDirectory);
        if (journal.Phase == ReadyToDelete)
        {
            await ResumePendingCommitAsync(installRoot, stateDirectory, cancellationToken);
            return;
        }
        await RollbackPendingAsync(installRoot, stateDirectory, journal);
    }

    internal static Task ResumePendingCommitAsync(string installRoot, string stateDirectory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journalPath = CommitJournalPath(stateDirectory);
        if (!File.Exists(journalPath)) return Task.CompletedTask;
        var journal = ReadCleanupJournal(stateDirectory);
        if (journal.Phase != ReadyToDelete)
            throw new InvalidDataException("Pending cleanup has no committed root outcome.");
        var quarantine = ValidateQuarantineJournalPath(installRoot, journal.Quarantine);
        var runtime = ValidateRuntimeJournalPath(stateDirectory, journal.RuntimeQuarantine);
        PreflightDelete(quarantine);
        PreflightDelete(runtime);
        if (runtime is not null && Directory.Exists(runtime)) Directory.Delete(runtime, recursive: true);
        var runtimeParent = runtime is null ? null : Directory.GetParent(runtime)?.FullName;
        if (runtimeParent is not null && Directory.Exists(runtimeParent)
            && !Directory.EnumerateFileSystemEntries(runtimeParent).Any())
        {
            Directory.Delete(runtimeParent);
        }
        if (quarantine is not null && Directory.Exists(quarantine)) Directory.Delete(quarantine, recursive: true);
        File.Delete(journalPath);
        return Task.CompletedTask;
    }

    private static CleanupJournal ReadCleanupJournal(string stateDirectory) =>
        JsonSerializer.Deserialize<CleanupJournal>(
            File.ReadAllText(CommitJournalPath(stateDirectory)), JsonOptions)
        ?? throw new InvalidDataException("Guard cleanup journal is invalid.");

    private static async Task RollbackPendingAsync(string installRoot, string stateDirectory,
        CleanupJournal journal)
    {
        var quarantine = ValidateQuarantineJournalPath(installRoot, journal.Quarantine);
        var runtime = ValidateRuntimeJournalPath(stateDirectory, journal.RuntimeQuarantine);
        await StopProcessesAsync(installRoot);
        if (quarantine is not null)
        {
            foreach (var relative in MigrationPayload)
            {
                var destination = GenerationBundleManifestLoader.SafePayloadPath(quarantine, relative);
                var source = GenerationBundleManifestLoader.SafePayloadPath(installRoot, relative);
                if (Directory.Exists(destination))
                {
                    if (Directory.Exists(source))
                        throw new InvalidDataException($"Rollback destination already exists: {relative}");
                    Directory.CreateDirectory(Path.GetDirectoryName(source)!);
                    Directory.Move(destination, source);
                }
                else if (File.Exists(destination))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(source)!);
                    File.Move(destination, source, overwrite: true);
                }
            }
            if (Directory.Exists(quarantine) && !Directory.EnumerateFileSystemEntries(quarantine).Any())
                Directory.Delete(quarantine);
        }
        RestoreRuntimeState(runtime, stateDirectory);
        File.Delete(CommitJournalPath(stateDirectory));
    }

    private void WriteCommitJournal()
    {
        var journalPath = CommitJournalPath(stateDirectory);
        var temporary = journalPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(
            new CleanupJournal(_phase, _quarantine, _runtimeQuarantine), JsonOptions));
        File.Move(temporary, journalPath, overwrite: true);
    }

    private void DeleteRuntimeQuarantine()
    {
        if (_runtimeQuarantine is null) return;
        if (Directory.Exists(_runtimeQuarantine)) Directory.Delete(_runtimeQuarantine, recursive: true);
        var parent = Directory.GetParent(_runtimeQuarantine)?.FullName;
        if (parent is not null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
            Directory.Delete(parent);
        _runtimeQuarantine = null;
    }

    private static void PreflightDelete(string? path)
    {
        if (path is null || !Directory.Exists(path)) return;
        if (new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Guard cleanup path is a reparse point.");
        foreach (var directory in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories))
        {
            if (new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Guard cleanup contains a reparse point.");
        }
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
        }
    }

    private static string? ValidateQuarantineJournalPath(string installRoot, string? path)
    {
        if (path is null) return null;
        var root = Path.GetFullPath(installRoot);
        var parent = Directory.GetParent(root)?.FullName
            ?? throw new InvalidDataException("Install root has no parent.");
        var candidate = Path.GetFullPath(path);
        var prefix = $".{new DirectoryInfo(root).Name}.guard-cleanup-";
        if (!string.Equals(Directory.GetParent(candidate)?.FullName, parent, StringComparison.OrdinalIgnoreCase)
            || !new DirectoryInfo(candidate).Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Guard cleanup journal path is outside its contract.");
        }
        return candidate;
    }

    private static string? ValidateRuntimeJournalPath(string stateDirectory, string? path)
    {
        if (path is null) return null;
        var root = Path.GetFullPath(Path.Combine(stateDirectory, "legacy-rollback-state"));
        var candidate = Path.GetFullPath(path);
        if (!candidate.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Runtime cleanup journal path is outside its contract.");
        }
        return candidate;
    }

    private static string CommitJournalPath(string stateDirectory) =>
        Path.Combine(stateDirectory, "guard-cleanup.json");

    private sealed record CleanupJournal(string? Phase, string? Quarantine, string? RuntimeQuarantine);


    internal async Task RollbackAsync()
    {
        if (!_started) return;
        var errors = new List<Exception>();
        try { await StopProcessesAsync(_installRoot); }
        catch (Exception ex) { errors.Add(ex); }
        try
        {
            var stableManifest = Path.Combine(_installRoot, "bundle.json");
            if (_stableManifestWritten && File.Exists(stableManifest)) File.Delete(stableManifest);
            foreach (var moved in Enumerable.Reverse(_moved))
            {
                if (Directory.Exists(moved.Destination))
                    Directory.Move(moved.Destination, moved.Source);
                else if (File.Exists(moved.Destination))
                    File.Move(moved.Destination, moved.Source, overwrite: true);
            }
            _moved.Clear();
            if (_quarantine is not null && Directory.Exists(_quarantine)
                && !Directory.EnumerateFileSystemEntries(_quarantine).Any())
            {
                Directory.Delete(_quarantine);
            }
        }
        catch (Exception ex) { errors.Add(ex); }
        try { RestoreRuntimeState(); }
        catch (Exception ex) { errors.Add(ex); }
        if (errors.Count == 0)
        {
            try { File.Delete(CommitJournalPath(stateDirectory)); }
            catch (Exception ex) { errors.Add(ex); }
        }
        if (errors.Count > 0) throw new AggregateException("Guard cleanup rollback failed.", errors);
    }

    private GenerationBundleManifest ReadOuterManifest()
    {
        return JsonSerializer.Deserialize<GenerationBundleManifest>(
            File.ReadAllText(Path.Combine(_installRoot, "bundle.json")), JsonOptions)
            ?? throw new InvalidDataException("Outer migration manifest is missing.");
    }

    private GenerationBundleManifest CreateStableManifest(GenerationBundleManifest outer)
    {
        var files = Directory.EnumerateFiles(_installRoot, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(_installRoot, path).Replace('\\', '/'))
            .Where(path => !path.Equals("bundle.json", StringComparison.OrdinalIgnoreCase)
                && !IsMigrationOwned(path)
                && !GenerationBundleManifestLoader.IsPersistentData(path))
            .Select(path => new GenerationBundleFile(path, HashFile(
                GenerationBundleManifestLoader.SafePayloadPath(_installRoot, path))))
            .ToArray();
        return new GenerationBundleManifest
        {
            ReleaseId = outer.ReleaseId,
            RuntimeIdentifier = outer.RuntimeIdentifier,
            ProtocolMajor = outer.ProtocolMajor,
            ProtocolMinorMinimum = outer.ProtocolMinorMinimum,
            ProtocolMinorMaximum = outer.ProtocolMinorMaximum,
            AppEntryPoint = outer.AppEntryPoint,
            KeeperEntryPoint = outer.KeeperEntryPoint,
            Files = files,
        };
    }

    private void ValidateBeforeChange(GenerationBundleManifest outer, GenerationBundleManifest stable)
    {
        GenerationBundleManifestLoader.ValidateReleaseId(stable.ReleaseId);
        if (outer.RuntimeIdentifier != "win-x64" || outer.ProtocolMajor != 1
            || outer.ProtocolMinorMinimum < 0 || outer.ProtocolMinorMaximum < outer.ProtocolMinorMinimum
            || outer.AppEntryPoint != "App/router-balancing.exe"
            || outer.KeeperEntryPoint != "Keeper/RouterBalancing.Keeper.exe"
            || stable.RuntimeIdentifier != outer.RuntimeIdentifier || stable.Files.Count == 0)
        {
            throw new InvalidDataException("Stable root manifest is invalid.");
        }
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in stable.Files)
        {
            if (IsMigrationOwned(file.Path) || !unique.Add(file.Path)
                || !HashFile(GenerationBundleManifestLoader.SafePayloadPath(_installRoot, file.Path))
                    .Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Stable root payload is incomplete or changed.");
            }
        }
        var expected = outer.Files.Where(file => !IsMigrationOwned(file.Path)
                && !file.Path.Equals("bundle.json", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(file => file.Path, file => file.Sha256, StringComparer.OrdinalIgnoreCase);
        if (expected.Count != stable.Files.Count || stable.Files.Any(file =>
                !expected.TryGetValue(file.Path, out var hash)
                || !hash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("Current root payload does not match the outer migration manifest.");
        }
        foreach (var required in new[]
        {
            "router-balancing.exe",
            "router-balancing.runtimeconfig.json",
            "hostfxr.dll",
            "Owner/RouterBalancing.SocketOwner.exe",
            stable.AppEntryPoint,
            stable.KeeperEntryPoint,
            "App/hostfxr.dll",
            "App/router-balancing.runtimeconfig.json",
            "Keeper/hostfxr.dll",
            "Keeper/RouterBalancing.Keeper.runtimeconfig.json",
        })
        {
            if (!unique.Contains(required)
                || !File.Exists(GenerationBundleManifestLoader.SafePayloadPath(_installRoot, required)))
            {
                throw new InvalidDataException($"Stable root entry point is missing: {required}");
            }
        }
    }

    private void ValidateCurrentPayload(string releaseId)
    {
        _ = GenerationBundleManifestLoader.LoadAndValidate(_installRoot, releaseId, "win-x64");
        foreach (var required in new[] { "router-balancing.exe", "Owner/RouterBalancing.SocketOwner.exe" })
        {
            if (!File.Exists(GenerationBundleManifestLoader.SafePayloadPath(_installRoot, required)))
                throw new InvalidDataException($"Current root entry point is missing: {required}");
        }
    }

    private void BeginCleanupJournal()
    {
        var parent = Directory.GetParent(_installRoot)?.FullName
            ?? throw new InvalidDataException("Install root has no parent for guard quarantine.");
        _quarantine = Path.Combine(parent,
            $".{new DirectoryInfo(_installRoot).Name}.guard-cleanup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_quarantine);
        WriteCommitJournal();
    }

    private void QuarantineMigrationPayload()
    {
        if (_quarantine is null) throw new InvalidOperationException("Cleanup journal was not initialized.");
        foreach (var relative in MigrationPayload)
        {
            var source = GenerationBundleManifestLoader.SafePayloadPath(_installRoot, relative);
            var destination = GenerationBundleManifestLoader.SafePayloadPath(_quarantine, relative);
            if (!Directory.Exists(source) && !File.Exists(source)) continue;
            MovePayloadEntryWithRetry(source, destination);
            _moved.Add(new MovedPayload(source, destination));
        }
        WriteCommitJournal();
    }

    private void RestoreRuntimeState()
    {
        RestoreRuntimeState(_runtimeQuarantine, stateDirectory);
        _runtimeQuarantine = null;
    }

    private static void RestoreRuntimeState(string? quarantine, string stateDirectory)
    {
        if (quarantine is null || !Directory.Exists(quarantine)) return;
        foreach (var file in Directory.EnumerateFiles(quarantine, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(quarantine, file).Replace('\\', '/');
            var destination = GenerationBundleManifestLoader.SafePayloadPath(stateDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (File.Exists(destination)) File.Delete(destination);
            File.Move(file, destination);
        }
        if (Directory.Exists(quarantine)) Directory.Delete(quarantine, recursive: true);
        var parent = Directory.GetParent(quarantine)?.FullName;
        if (parent is not null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
            Directory.Delete(parent);
    }

    private static bool IsMigrationOwned(string path) =>
        path.StartsWith("Generations/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("LegacyMigration/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("LegacyBackup/", StringComparison.OrdinalIgnoreCase)
        || path.Equals("LegacyRecovery.ps1", StringComparison.OrdinalIgnoreCase)
        || path.Equals("LegacyRecovery.cmd", StringComparison.OrdinalIgnoreCase)
        || path.Equals("legacy-migration.json", StringComparison.OrdinalIgnoreCase)
        || path.Equals("router-balancing-launcher.cmd", StringComparison.OrdinalIgnoreCase)
        || path.Equals("start-current-generation.ps1", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Đưa file legacy không còn trong outer manifest sang quarantine để guard validation chỉ
    /// thấy payload mới; migration-owned và persistent data được giữ nguyên tại chỗ.
    /// </summary>
    /// <param name="installRoot">Install root có outer manifest tại bundle.json.</param>
    /// <param name="quarantineDirectory">Thư mục quarantine cùng volume, bên ngoài install root.</param>
    /// <returns><see langword="true"/> nếu đã đưa ít nhất một file sang quarantine.</returns>
    /// <exception cref="InvalidDataException">Quarantine đã có nội dung hoặc thiếu outer manifest.</exception>
    internal static bool EvacuateLegacyResidue(string installRoot, string quarantineDirectory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
        var quarantine = Path.GetFullPath(quarantineDirectory);
        if (Directory.Exists(quarantine) && Directory.EnumerateFileSystemEntries(quarantine).Any())
            throw new InvalidDataException("Flat quarantine must be empty or restored first.");
        var outer = JsonSerializer.Deserialize<GenerationBundleManifest>(
            File.ReadAllText(Path.Combine(root, "bundle.json")), JsonOptions)
            ?? throw new InvalidDataException("Outer migration manifest is missing.");
        var allowed = outer.Files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var residue = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.Equals("bundle.json", StringComparison.OrdinalIgnoreCase)
                && !allowed.Contains(path)
                && !IsMigrationOwned(path)
                && !GenerationBundleManifestLoader.IsPersistentData(path))
            .ToArray();
        if (residue.Length == 0) return false;
        var movedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Directory.CreateDirectory(quarantine);
            foreach (var relative in residue)
            {
                var source = GenerationBundleManifestLoader.SafePayloadPath(root, relative);
                var destination = GenerationBundleManifestLoader.SafePayloadPath(quarantine, relative);
                MovePayloadEntryWithRetry(source, destination);
                for (var directory = Directory.GetParent(source); directory is not null;
                     directory = Directory.GetParent(directory.FullName))
                {
                    if (!directory.FullName.StartsWith(root + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase)) break;
                    movedDirectories.Add(directory.FullName);
                }
            }
            // Cosmetic cleanup: lỗi transient khi xóa thư mục rỗng không được undo các move đã thành công.
            try
            {
                foreach (var directory in movedDirectories.OrderByDescending(path => path.Length))
                {
                    if (!Directory.Exists(directory)
                        || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0
                        || Directory.EnumerateFileSystemEntries(directory).Any()) continue;
                    Directory.Delete(directory);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort: thư mục trống còn sót không ảnh hưởng correctness của evacuation.
            }
            return true;
        }
        catch
        {
            PreviousReleaseRecovery.RestorePreviousFlatFiles(root, quarantine);
            throw;
        }
    }

    private static string HashFile(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private const int PayloadMoveAttempts = 15;

    /// <summary>
    /// Move payload có retry giới hạn: handle Windows nhả chậm sau kill (WebView2 child,
    /// crashpad, AV) là transient — không được kết luận migration hỏng chỉ vì chúng.
    /// </summary>
    private static void MovePayloadEntryWithRetry(string source, string destination)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(source))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    Directory.Move(source, destination);
                }
                else if (File.Exists(source))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Move(source, destination);
                }
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                && attempt < PayloadMoveAttempts - 1)
            {
                Thread.Sleep(1000);
            }
        }
    }

    internal static async Task StopProcessesAsync(string payloadRoot)
    {
        var expected = new[] { "App/router-balancing.exe", "Owner/RouterBalancing.SocketOwner.exe",
            "Keeper/RouterBalancing.Keeper.exe" }
            .Select(relative => GenerationBundleManifestLoader.SafePayloadPath(payloadRoot, relative))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matches = new List<(Process Process, string Executable, long StartedUtcTicks)>();
        try
        {
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (process.HasExited) { process.Dispose(); continue; }
                    var executable = process.MainModule?.FileName;
                    if (executable is null || !expected.Contains(executable)) { process.Dispose(); continue; }
                    matches.Add((process, executable, process.StartTime.ToUniversalTime().Ticks));
                }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
                    or System.ComponentModel.Win32Exception)
                {
                    process.Dispose();
                }
            }
            if (matches.GroupBy(match => match.Executable, StringComparer.OrdinalIgnoreCase)
                .Any(group => group.Count() > 1))
                throw new InvalidOperationException("Multiple candidate processes match a payload path.");
            foreach (var match in matches)
            {
                try
                {
                    if (match.Process.HasExited) continue;
                    var executable = match.Process.MainModule?.FileName;
                    if (!string.Equals(executable, match.Executable, StringComparison.OrdinalIgnoreCase)
                        || match.Process.StartTime.ToUniversalTime().Ticks != match.StartedUtcTicks)
                        throw new InvalidOperationException("Candidate process identity changed during cleanup.");
                    // Tree kill: con WebView2/crashpad của candidate App giữ CWD trong generation
                    // và chặn move quarantine nếu chỉ kill exact-PID.
                    match.Process.Kill(entireProcessTree: true);
                    await match.Process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
                    or System.ComponentModel.Win32Exception)
                {
                    if (!match.Process.HasExited) throw;
                }
            }
        }
        finally
        {
            foreach (var match in matches) match.Process.Dispose();
        }
    }

    private sealed record MovedPayload(string Source, string Destination);
}

internal sealed record LegacyMigrationCleanupResult(int AppProcessId, string ReleaseId);
