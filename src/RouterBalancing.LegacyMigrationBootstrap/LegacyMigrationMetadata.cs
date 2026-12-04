using System.Text.Json;
using RouterBalancing.Contracts.Generations;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Các relative paths và release identity mà bootstrapper được phép sử dụng.</summary>
public sealed record LegacyMigrationMetadata
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public required string ReleaseId { get; init; }
    public required string PackagePath { get; init; }
    public required string SignaturePath { get; init; }
    public required string LegacyBackupPath { get; init; }

    /// <summary>Parse metadata và từ chối mọi path khác canonical package contract.</summary>
    public static LegacyMigrationMetadata Parse(string json)
    {
        ArgumentException.ThrowIfNullOrEmpty(json);
        LegacyMigrationMetadata metadata;
        try
        {
            metadata = JsonSerializer.Deserialize<LegacyMigrationMetadata>(json, JsonOptions)
                ?? throw new InvalidDataException("Legacy migration metadata is missing.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Legacy migration metadata is invalid.", ex);
        }

        GenerationBundleManifestLoader.ValidateReleaseId(metadata.ReleaseId);
        ValidatePath(metadata.PackagePath, "LegacyMigration/package.zip");
        ValidatePath(metadata.SignaturePath, "LegacyMigration/package.zip.sig");
        ValidatePath(metadata.LegacyBackupPath, "LegacyBackup/v1.12.4");
        return metadata;
    }

    private static void ValidatePath(string actual, string expected)
    {
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new InvalidDataException("Legacy migration path is outside the canonical package layout.");
    }
}
