using System.Text.Json;
using System.Text.Json.Serialization;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Persist outcome sau validation, không dùng outcome như authorization evidence.</summary>
public sealed class MigrationOutcomeStore(string stateDirectory)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = true,
    };

    private readonly string _path = Path.Combine(stateDirectory, "legacy-bootstrap-result.json");

    /// <summary>Ghi outcome atomically bằng temporary file cùng thư mục rồi replace.</summary>
    public async Task WriteAsync(MigrationOutcome outcome, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        outcome.Validate();
        Directory.CreateDirectory(stateDirectory);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(outcome, JsonOptions), cancellationToken);
        File.Move(temporary, _path, overwrite: true);
    }
}
