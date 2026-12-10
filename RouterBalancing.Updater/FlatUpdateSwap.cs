using System.Text.Json;

namespace RouterBalancing.Updater;

/// <summary>Directory swap có journal để flat update không để lại runtime trộn hai versions sau lỗi/crash.</summary>
internal sealed class FlatUpdateSwap
{
    private const string Prepared = "Prepared";
    private const string BackedUp = "BackedUp";
    private const string Swapped = "Swapped";
    private const string Committed = "Committed";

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
        DeleteDirectory(BackupDirectory);
        DeleteDirectory(CandidateDirectory);
        File.Delete(_journalPath);
    }

    internal void Rollback() => Restore(_appDirectory, _journalPath);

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
        if (record.State == Committed)
        {
            DeleteDirectory(record.CandidateDirectory);
            DeleteDirectory(record.BackupDirectory);
            File.Delete(journal);
            return;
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
        Directory.Move(record.BackupDirectory, app);
        if (Directory.Exists(record.CandidateDirectory)) Quarantine(record.CandidateDirectory);
        File.Delete(journal);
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

    private sealed record SwapJournal(string BackupDirectory, string CandidateDirectory, string State);
}
