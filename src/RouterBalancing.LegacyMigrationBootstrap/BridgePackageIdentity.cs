using RouterBalancing.Contracts.Generations;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Identity tách biệt của outer và nested immutable packages.</summary>
public sealed record BridgePackageIdentity
{
    public required string OuterReleaseId { get; init; }
    public required string MigrationReleaseId { get; init; }
    public required string PackageId { get; init; }
    public required string OuterManifestHash { get; init; }
    public required string MigrationManifestHash { get; init; }

    /// <summary>Tạo identity nhất quán giữa release tag và hai signed manifests.</summary>
    public static BridgePackageIdentity Create(string outerReleaseId, string packageId,
        string outerManifestHash, string migrationManifestHash)
    {
        GenerationBundleManifestLoader.ValidateReleaseId(outerReleaseId);
        var migrationReleaseId = outerReleaseId + "-legacy";
        GenerationBundleManifestLoader.ValidateReleaseId(migrationReleaseId);
        if (!string.Equals(packageId, "v" + outerReleaseId, StringComparison.Ordinal))
            throw new InvalidDataException("Package identity does not match the release identity.");
        ValidateHash(outerManifestHash);
        ValidateHash(migrationManifestHash);
        return new BridgePackageIdentity
        {
            OuterReleaseId = outerReleaseId,
            MigrationReleaseId = migrationReleaseId,
            PackageId = packageId,
            OuterManifestHash = outerManifestHash,
            MigrationManifestHash = migrationManifestHash,
        };
    }

    private static void ValidateHash(string hash)
    {
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("Manifest hash must be a SHA-256 hexadecimal value.");
    }
}
