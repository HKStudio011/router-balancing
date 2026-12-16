using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RouterBalancing.Contracts.Updates;

namespace RouterBalancing.Core.Update;

/// <summary>Event progress có timestamp và diagnostics đã redact.</summary>
public sealed record UpdateProgressEntry(DateTimeOffset At, string Phase, JsonNode? Details);

/// <summary>Bộ phát progress dùng chung cho updater/guard/recovery, không ghi secret/prompt body.</summary>
public sealed class UpdateProgressReporter
{
    private static readonly HashSet<string> SensitiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "apiKey", "authorization", "capability", "privateKey", "prompt", "response",
        "requestBody", "responseBody", "clientKey", "secret", "password", "token",
        "accessToken", "refreshToken", "idToken", "clientSecret", "apiSecret",
        "credential", "credentials", "messages", "input", "body", "publicHeaders",
    };

    private readonly List<UpdateProgressEntry> _events = [];
    private readonly object _sync = new();
    private readonly string? _journalPath;
    private readonly string? _mutexName;
    private ComponentUpdateOutcome? _terminalOutcome;

    /// <summary>Tạo reporter in-memory hoặc đọc/ghi JSONL journal dùng chung giữa các process.</summary>
    public UpdateProgressReporter(string? journalPath = null)
    {
        _journalPath = journalPath;
        if (journalPath is null) return;
        _mutexName = "Local\\RouterBalancing.UpdateProgress." + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(journalPath).ToUpperInvariant())));
        ComponentUpdateOutcome? terminalOutcome;
        var entries = ReadJournal(journalPath, out terminalOutcome);
        foreach (var entry in entries) _events.Add(entry);
        TerminalOutcome = terminalOutcome;
    }

    /// <summary>Tạo reporter tại runtime root, không phải role directory của Owner.</summary>
    public static UpdateProgressReporter ForRoleDirectory(string roleDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(roleDirectory);
        if (Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY") is { Length: > 0 } runtime)
            return new UpdateProgressReporter(Path.Combine(runtime, "update-progress.jsonl"));
        var directory = new DirectoryInfo(Path.GetFullPath(roleDirectory));
        var runtimeRoot = directory.Name.Equals("runtime", StringComparison.OrdinalIgnoreCase)
            && directory.Parent is not null ? directory.Parent.FullName : directory.FullName;
        return new UpdateProgressReporter(Path.Combine(runtimeRoot, "update-progress.jsonl"));
    }

    public IReadOnlyList<UpdateProgressEntry> Events
    {
        get
        {
            if (_journalPath is not null)
            {
                var persisted = ReadJournal(_journalPath, out _);
                lock (_sync)
                {
                    var merged = persisted.ToList();
                    foreach (var entry in _events)
                    {
                        if (!merged.Any(current => current.At == entry.At && current.Phase == entry.Phase))
                            merged.Add(entry);
                    }
                    return merged.OrderBy(entry => entry.At).ToArray();
                }
            }
            lock (_sync) return _events.ToArray();
        }
    }

    public ComponentUpdateOutcome? TerminalOutcome
    {
        get
        {
            if (_journalPath is not null)
            {
                foreach (var entry in Events.Reverse())
                {
                    if (Enum.TryParse<ComponentUpdateOutcome>(entry.Phase, out var outcome)) return outcome;
                }
            }
            return _terminalOutcome;
        }
        private set => _terminalOutcome = value;
    }

    public void Report(string phase, object? details = null) => ReportCore(phase, details, null);

    public ComponentUpdateOutcome Complete(bool ready, ComponentUpdateOutcome outcome)
    {
        if (!ready) outcome = ComponentUpdateOutcome.RecoveryRequired;
        TerminalOutcome = outcome;
        ReportCore(outcome.ToString(), null, outcome);
        return outcome;
    }

    private void ReportCore(string phase, object? details, ComponentUpdateOutcome? outcome)
    {
        ArgumentException.ThrowIfNullOrEmpty(phase);
        var entry = new UpdateProgressEntry(DateTimeOffset.UtcNow, phase, Redact(details));
        lock (_sync) _events.Add(entry);
        Append(entry, outcome);
    }

    private void Append(UpdateProgressEntry entry, ComponentUpdateOutcome? outcome)
    {
        if (_journalPath is null) return;
        try
        {
            var directory = Path.GetDirectoryName(_journalPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            using var mutex = new Mutex(false, _mutexName);
            var acquired = false;
            try
            {
                try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) return;
                var payload = new
                {
                    at = entry.At,
                    phase = entry.Phase,
                    details = entry.Details,
                    outcome = outcome?.ToString(),
                };
                using var stream = new FileStream(_journalPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.ReadWrite);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                if (stream.Length > 0)
                {
                    stream.Seek(-1, SeekOrigin.End);
                    if (stream.ReadByte() != (byte)'\n')
                    {
                        stream.Seek(0, SeekOrigin.End);
                        writer.WriteLine();
                    }
                }
                stream.Seek(0, SeekOrigin.End);
                writer.WriteLine(JsonSerializer.Serialize(payload));
                writer.Flush();
            }
            finally
            {
                if (acquired) mutex.ReleaseMutex();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or AbandonedMutexException or System.Threading.WaitHandleCannotBeOpenedException)
        {
            // Progress là diagnostics; lỗi journal không được đổi update/recovery outcome.
        }
    }

    private static IReadOnlyList<UpdateProgressEntry> ReadJournal(string path,
        out ComponentUpdateOutcome? terminalOutcome)
    {
        var entries = new List<UpdateProgressEntry>();
        terminalOutcome = null;
        try
        {
            if (!File.Exists(path)) return entries;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    var entry = new UpdateProgressEntry(
                        root.GetProperty("at").GetDateTimeOffset(),
                        root.GetProperty("phase").GetString()
                            ?? throw new InvalidDataException("Progress phase is missing."),
                        root.TryGetProperty("details", out var details)
                            ? JsonNode.Parse(details.GetRawText()) : null);
                    entries.Add(entry);
                    if (root.TryGetProperty("outcome", out var outcome)
                        && Enum.TryParse<ComponentUpdateOutcome>(outcome.GetString(), out var parsed))
                    {
                        terminalOutcome = parsed;
                    }
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException
                    or KeyNotFoundException or InvalidOperationException)
                {
                    // Dòng đang ghi dở hoặc cũ không được che các event hợp lệ còn lại.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Journal không đọc được thì reporter vẫn tiếp tục in-memory.
        }
        return entries;
    }

    private static JsonNode? Redact(object? details)
    {
        if (details is null) return null;
        var node = JsonSerializer.SerializeToNode(details);
        return RedactNode(node);
    }

    private static JsonNode? RedactNode(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (var name in obj.Select(pair => pair.Key).ToArray())
            {
                if (IsSensitive(name))
                {
                    obj[name] = "[redacted]";
                    continue;
                }
                var current = obj[name];
                var redacted = RedactNode(current);
                // JsonNode đã có parent không được gán lại vào cùng container. Recursion
                // mutate container tại chỗ; scalar an toàn giữ nguyên reference.
                if (!ReferenceEquals(current, redacted)) obj[name] = redacted;
            }
            return obj;
        }
        if (node is JsonArray array)
        {
            for (var index = 0; index < array.Count; index++)
            {
                var current = array[index];
                var redacted = RedactNode(current);
                if (!ReferenceEquals(current, redacted)) array[index] = redacted;
            }
            return array;
        }
        return node;
    }

    private static bool IsSensitive(string name)
    {
        var normalized = name.Replace("_", string.Empty).Replace("-", string.Empty);
        return SensitiveNames.Contains(normalized);
    }
}
