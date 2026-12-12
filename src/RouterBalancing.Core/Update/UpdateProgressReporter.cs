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

    public IReadOnlyList<UpdateProgressEntry> Events => _events.ToArray();
    public ComponentUpdateOutcome? TerminalOutcome { get; private set; }

    public void Report(string phase, object? details = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(phase);
        _events.Add(new UpdateProgressEntry(DateTimeOffset.UtcNow, phase, Redact(details)));
    }

    public ComponentUpdateOutcome Complete(bool ready, ComponentUpdateOutcome outcome)
    {
        if (!ready) outcome = ComponentUpdateOutcome.RecoveryRequired;
        TerminalOutcome = outcome;
        Report(outcome.ToString());
        return outcome;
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
