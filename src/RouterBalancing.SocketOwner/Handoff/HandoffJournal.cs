using System.Text.Json;

namespace RouterBalancing.SocketOwner.Handoff;

/// <summary>Durable handoff journal để phân biệt commit đã xảy ra với ack bị mất.</summary>
public sealed class HandoffJournal
{
    private readonly string _path;
    private readonly object _sync = new();

    /// <summary>Tạo journal tại path trong runtime state directory.</summary>
    public HandoffJournal(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
    }

    /// <summary>Ghi snapshot bằng temp-file + atomic replace, không chứa secret/body.</summary>
    public void Record(HandoffSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_sync)
        {
            var record = new JournalEntry(session.HandoffId, session.HandoffEpoch,
                session.OldGenerationId, session.NewGenerationId, session.State.ToString(),
                session.ActivationCommittedAt, session.DrainCertificate);
            var temporary = _path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temporary, JsonSerializer.Serialize(record));
            File.Move(temporary, _path, overwrite: true);
        }
    }

    /// <summary>Đọc committed snapshot gần nhất nếu journal hợp lệ.</summary>
    public JournalEntry? LoadLatest()
    {
        lock (_sync)
        {
            if (!File.Exists(_path)) return null;
            return JsonSerializer.Deserialize<JournalEntry>(File.ReadAllText(_path));
        }
    }

    /// <summary>Journal record tối thiểu cho reconciliation.</summary>
    public sealed record JournalEntry(Guid HandoffId, ulong HandoffEpoch, Guid OldGenerationId,
        Guid NewGenerationId, string State, DateTimeOffset? ActivationCommittedAt,
        DrainCertificate? Certificate = null);
}
