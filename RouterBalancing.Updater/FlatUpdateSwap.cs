using System.Text.Json;

namespace RouterBalancing.Updater;

/// <summary>Directory swap có journal để flat update không để lại runtime trộn hai versions sau lỗi/crash.</summary>
internal sealed class FlatUpdateSwap
{
    private const string Prepared = "Prepared";
    private const string BackedUp = "BackedUp";
    private const string Swapped = "Swapped";
    private const string Committed = "Committed";
    private const string RollingBack = "RollingBack";
    private const string RolledBack = "RolledBack";
    private const string RecoveryRequired = "RecoveryRequired";

    private readonly string _appDirectory;
    private readonly string _journalPath;

    private FlatUpdateSwap(string appDirectory, string backupDirectory, string candidateDirectory,
        string journalPath)
    {
        _appDirectory = appDirectory;
        BackupDirectory = backupDirectory;
        CandidateDirectory = candidateDirectory;
        _journalPath = journalPath;
    }

    internal string BackupDirectory { get; }
    internal string CandidateDirectory { get; }

    internal static FlatUpdateSwap Apply(string stagingDirectory, string appDirectory)
    {
        var staging = Normalize(stagingDirectory);
        var app = Normalize(appDirectory);
        if (!Directory.Exists(staging)) throw new DirectoryNotFoundException(staging);
        if (!Directory.Exists(app)) throw new DirectoryNotFoundException(app);
        var parent = Directory.GetParent(app)?.FullName
            ?? throw new InvalidDataException("Application directory must have a parent directory.");
        RecoverIncomplete(app);

        var suffix = Guid.NewGuid().ToString("N");
        var name = new DirectoryInfo(app).Name;
        var candidate = Path.Combine(parent, $".{name}.candidate-{suffix}");
        var backup = Path.Combine(parent, $".{name}.backup-{suffix}");
        var journal = GetJournalPath(app);
        try
        {
            // Candidate được dựng cạnh App nên cả hai rename sau đây đều cùng volume và atomic.
            Directory.CreateDirectory(candidate);
            UpdateStager.CopyDirectory(staging, candidate);
            WriteJournal(journal, new SwapJournal(backup, candidate, Prepared));
            Directory.Move(app, backup);
            WriteJournal(journal, new SwapJournal(backup, candidate, BackedUp));
            Directory.Move(candidate, app);
            WriteJournal(journal, new SwapJournal(backup, candidate, Swapped));
            return new FlatUpdateSwap(app, backup, candidate, journal);
        }
        catch (Exception updateError)
        {
            try
            {
                if (File.Exists(journal)) Restore(app, journal);
                else if (Directory.Exists(candidate)) Directory.Delete(candidate, recursive: true);
            }
            catch (Exception rollbackError)
            {
                throw new InvalidOperationException("Flat update failed and its rollback also failed.",
                    new AggregateException(updateError, rollbackError));
            }
            throw;
        }
    }

    internal void Commit()
    {
        WriteJournal(_journalPath, new SwapJournal(BackupDirectory, CandidateDirectory, Committed));
        DeleteFailedDirectories(_appDirectory);
        DeleteDirectory(BackupDirectory);
        DeleteDirectory(CandidateDirectory);
        File.Delete(_journalPath);
    }

    /// <summary>Khôi phục old payload từ backup nhưng giữ backup/journal tới khi old App ready.</summary>
    internal void Rollback()
    {
        var record = ReadJournal(_journalPath);
        ValidateJournalPaths(_appDirectory, record);
        if (record.State != Swapped)
            throw new InvalidOperationException("Flat update rollback requires a swapped candidate.");
        WriteJournal(_journalPath, new SwapJournal(BackupDirectory, CandidateDirectory, RollingBack));
        if (Directory.Exists(_appDirectory)) Quarantine(_appDirectory);
        Directory.CreateDirectory(CandidateDirectory);
        UpdateStager.CopyDirectory(BackupDirectory, CandidateDirectory);
        Directory.Move(CandidateDirectory, _appDirectory);
    }

    /// <summary>Chỉ gọi sau old-App readiness; xóa backup và journal của rollback đã xác nhận.</summary>
    internal void CompleteRollback()
    {
        WriteJournal(_journalPath, new SwapJournal(BackupDirectory, CandidateDirectory, RolledBack));
        DeleteFailedDirectories(_appDirectory);
        DeleteDirectory(BackupDirectory);
        DeleteDirectory(CandidateDirectory);
        File.Delete(_journalPath);
    }

    /// <summary>Giữ payload và durable diagnostics khi old App không đạt readiness.</summary>
    internal void MarkRecoveryRequired(string error)
    {
        ArgumentException.ThrowIfNullOrEmpty(error);
        WriteJournal(_journalPath, new SwapJournal(BackupDirectory, CandidateDirectory,
            RecoveryRequired, error));
    }

    internal static void RecoverIncomplete(string appDirectory)
    {
        var journal = GetJournalPath(appDirectory);
        if (File.Exists(journal)) Restore(Normalize(appDirectory), journal);
    }

    internal static string GetJournalPath(string appDirectory)
    {
        var app = Normalize(appDirectory);
        var parent = Directory.GetParent(app)?.FullName
            ?? throw new InvalidDataException("Application directory must have a parent directory.");
        return Path.Combine(parent, $".{new DirectoryInfo(app).Name}.update-recovery.json");
    }

    private static void Restore(string app, string journal)
    {
        var record = ReadJournal(journal);
        ValidateJournalPaths(app, record);
        if (record.State is Committed or RolledBack)
        {
            DeleteFailedDirectories(app);
            DeleteDirectory(record.CandidateDirectory);
            DeleteDirectory(record.BackupDirectory);
            File.Delete(journal);
            return;
        }
        if (record.State is RollingBack or RecoveryRequired)
        {
            // Không update đè lên rollback chưa có readiness evidence; backup phải được giữ
            // để operator/supervisor tiếp tục recovery thay vì tự xóa recovery metadata.
            throw new InvalidOperationException("A previous flat update rollback requires recovery.");
        }

        if (record.State is not (Prepared or BackedUp or Swapped))
            throw new InvalidDataException("Flat update journal has an unknown state.");

        if (!Directory.Exists(record.BackupDirectory))
        {
            // Prepared trước rename vẫn có App gốc; mọi state khác đều cần backup để recovery.
            if (record.State == Prepared && Directory.Exists(app))
            {
                DeleteDirectory(record.CandidateDirectory);
                File.Delete(journal);
                return;
            }
            throw new InvalidOperationException("Flat update backup is missing; recovery is required.");
        }

        if (Directory.Exists(app)) Quarantine(app);
        if (Directory.Exists(record.CandidateDirectory)) Quarantine(record.CandidateDirectory);
        // Failed dirs phải được xóa trước khi backup rời journal; nếu lock, retry vẫn restore được.
        DeleteFailedDirectories(app);
        Directory.Move(record.BackupDirectory, app);
        File.Delete(journal);
    }

    private static void DeleteFailedDirectories(string appDirectory)
    {
        var app = Normalize(appDirectory);
        var parent = Directory.GetParent(app)?.FullName
            ?? throw new InvalidDataException("Application directory has no parent for failed cleanup.");
        var prefix = $".{new DirectoryInfo(app).Name}.failed-";
        foreach (var directory in Directory.EnumerateDirectories(parent))
        {
            var name = new DirectoryInfo(directory).Name;
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var suffix = name[prefix.Length..];
            if (suffix.Length != 32 || suffix.Any(character => !Uri.IsHexDigit(character))) continue;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void Quarantine(string directory)
    {
        var full = Normalize(directory);
        var parent = Directory.GetParent(full)?.FullName
            ?? throw new InvalidDataException("Quarantine directory must have a parent.");
        var failed = Path.Combine(parent,
            $".{new DirectoryInfo(full).Name}.failed-{Guid.NewGuid():N}");
        Directory.Move(full, failed);
    }

    private static void ValidateJournalPaths(string app, SwapJournal record)
    {
        var appName = new DirectoryInfo(app).Name;
        var parent = Directory.GetParent(app)?.FullName
            ?? throw new InvalidDataException("Application directory must have a parent directory.");
        var backup = Normalize(record.BackupDirectory);
        var candidate = Normalize(record.CandidateDirectory);
        var backupSuffix = ValidateSibling(parent, appName, backup, "backup");
        var candidateSuffix = ValidateSibling(parent, appName, candidate, "candidate");
        if (!string.Equals(backupSuffix, candidateSuffix, StringComparison.Ordinal))
            throw new InvalidDataException("Flat update journal paths do not form a generated swap pair.");
    }

    private static string ValidateSibling(string parent, string appName, string path, string kind)
    {
        if (!string.Equals(Directory.GetParent(path)?.FullName, parent, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Flat update journal contains a non-sibling recovery path.");
        var prefix = $".{appName}.{kind}-";
        var name = new DirectoryInfo(path).Name;
        if (!name.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException("Flat update journal contains an unexpected recovery directory name.");
        var suffix = name[prefix.Length..];
        if (suffix.Length != 32 || suffix.Any(character => !Uri.IsHexDigit(character)))
            throw new InvalidDataException("Flat update journal recovery suffix is invalid.");
        if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Flat update recovery directories cannot be reparse points.");
        return suffix;
    }

    private static void WriteJournal(string path, SwapJournal record)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(record));
        File.Move(temporary, path, overwrite: true);
    }

    private static SwapJournal ReadJournal(string path)
    {
        var record = JsonSerializer.Deserialize<SwapJournal>(File.ReadAllText(path));
        if (record is null || string.IsNullOrEmpty(record.BackupDirectory)
            || string.IsNullOrEmpty(record.CandidateDirectory))
            throw new InvalidDataException("Flat update journal is invalid.");
        return record;
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    private static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private sealed record SwapJournal(string BackupDirectory, string CandidateDirectory, string State,
        string? Error = null);
}
