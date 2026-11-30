using System.Text.Json;

namespace RouterBalancing.Updater;

/// <summary>Trạng thái install của một immutable generation.</summary>
internal enum GenerationInstallState
{
    Staged,
    Committed,
    Quarantined,
}

/// <summary>Journal install/reconciliation; cleanup chỉ chạy trên quarantine đã hết hạn.</summary>
internal sealed class GenerationInstallJournal
{
    private readonly string _root;
    private readonly string _journalPath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _sync = new();
    private readonly Dictionary<string, InstallRecord> _records = new(StringComparer.OrdinalIgnoreCase);

    internal GenerationInstallJournal(string root, Func<DateTimeOffset>? clock = null)
    {
        _root = Path.GetFullPath(root);
        Directory.CreateDirectory(_root);
        _journalPath = Path.Combine(_root, "generation-install-journal.json");
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        if (File.Exists(_journalPath))
        {
            var existing = JsonSerializer.Deserialize<InstallRecord[]>(File.ReadAllText(_journalPath)) ?? [];
            foreach (var record in existing) _records[record.ReleaseId] = record;
        }
    }

    internal void RecordStaged(string releaseId, string stagingPath) =>
        Write(releaseId, GenerationInstallState.Staged, stagingPath);

    internal InstallRecord? Get(string releaseId)
    {
        lock (_sync) return _records.TryGetValue(releaseId, out var record) ? record with { } : null;
    }

    internal void Reconcile()
    {
        foreach (var pending in Snapshot().Where(record => record.State == GenerationInstallState.Staged))
        {
            var final = Path.Combine(_root, "Generations", pending.ReleaseId);
            try
            {
                if (Directory.Exists(final))
                {
                    GenerationPackageValidator.Validate(final, pending.ReleaseId, "win-x64");
                    Write(pending.ReleaseId, GenerationInstallState.Committed, final);
                    continue;
                }
                if (!Directory.Exists(pending.PayloadPath))
                {
                    Write(pending.ReleaseId, GenerationInstallState.Quarantined, pending.PayloadPath);
                    continue;
                }
                final = UpdateStager.CommitGeneration(pending.PayloadPath,
                    Path.Combine(_root, "Generations"), pending.ReleaseId);
                Write(pending.ReleaseId, GenerationInstallState.Committed, final);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                Write(pending.ReleaseId, GenerationInstallState.Quarantined, pending.PayloadPath);
            }
        }
    }

    internal void CleanupQuarantined(TimeSpan olderThan)
    {
        var now = _clock();
        foreach (var record in Snapshot().Where(item => item.State == GenerationInstallState.Quarantined
                     && now - item.UpdatedUtc > olderThan))
        {
            var fullPath = Path.GetFullPath(record.PayloadPath);
            if (!fullPath.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            if (Directory.Exists(fullPath)) Directory.Delete(fullPath, recursive: true);
        }
    }

    private IReadOnlyList<InstallRecord> Snapshot()
    {
        lock (_sync) return _records.Values.Select(record => record with { }).ToArray();
    }

    private void Write(string releaseId, GenerationInstallState state, string payloadPath)
    {
        lock (_sync)
        {
            _records[releaseId] = new InstallRecord(releaseId, state, payloadPath, _clock());
            var temporary = _journalPath + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temporary, JsonSerializer.Serialize(_records.Values));
            File.Move(temporary, _journalPath, overwrite: true);
        }
    }

    internal sealed record InstallRecord(string ReleaseId, GenerationInstallState State,
        string PayloadPath, DateTimeOffset UpdatedUtc);
}
