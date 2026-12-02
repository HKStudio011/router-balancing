using RouterBalancing.LegacyMigrationBootstrap;

namespace router_balancing_test.Update;

public sealed class LegacyMigrationMetadataTests
{
    [Fact]
    public void Parse_ValidMetadata_ReturnsCanonicalValues()
    {
        const string json = """
            {
              "releaseId": "1.13.2-legacy",
              "packagePath": "LegacyMigration/package.zip",
              "signaturePath": "LegacyMigration/package.zip.sig",
              "legacyBackupPath": "LegacyBackup/v1.12.4"
            }
            """;

        var metadata = LegacyMigrationMetadata.Parse(json);

        Assert.Equal("1.13.2-legacy", metadata.ReleaseId);
        Assert.Equal("LegacyMigration/package.zip", metadata.PackagePath);
        Assert.Equal("LegacyMigration/package.zip.sig", metadata.SignaturePath);
        Assert.Equal("LegacyBackup/v1.12.4", metadata.LegacyBackupPath);
    }

    [Theory]
    [InlineData("../package.zip")]
    [InlineData("/package.zip")]
    [InlineData("C:/package.zip")]
    [InlineData("Other/package.zip")]
    public void Parse_InvalidPackagePath_Throws(string packagePath)
    {
        var json = $$"""
            {
              "releaseId": "1.13.2-legacy",
              "packagePath": "{{packagePath}}",
              "signaturePath": "LegacyMigration/package.zip.sig",
              "legacyBackupPath": "LegacyBackup/v1.12.4"
            }
            """;

        Assert.Throws<InvalidDataException>(() => LegacyMigrationMetadata.Parse(json));
    }

    [Fact]
    public void BridgeIdentity_Create_UsesDistinctMigrationIdentity()
    {
        var identity = BridgePackageIdentity.Create("1.13.2", "v1.13.2",
            new string('a', 64), new string('b', 64));

        Assert.Equal("1.13.2", identity.OuterReleaseId);
        Assert.Equal("1.13.2-legacy", identity.MigrationReleaseId);
        Assert.Equal("v1.13.2", identity.PackageId);
        Assert.Equal(new string('a', 64), identity.OuterManifestHash);
        Assert.Equal(new string('b', 64), identity.MigrationManifestHash);
    }

    [Fact]
    public void BridgeIdentity_MismatchedPackageId_Throws()
    {
        Assert.Throws<InvalidDataException>(() => BridgePackageIdentity.Create("1.13.2", "v9.0.0",
            new string('a', 64), new string('b', 64)));
    }

    [Fact]
    public void Outcome_CommittedWithAppPid_IsValid()
    {
        var outcome = new MigrationOutcome
        {
            State = MigrationOutcomeState.Committed,
            ReleaseId = "1.13.2-legacy",
            GenerationDirectory = @"C:\install\Generations\1.13.2-legacy",
            AppProcessId = 123,
            ProcessExitCode = 0,
        };

        outcome.Validate();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Outcome_NonPositivePid_Throws(int processId)
    {
        var outcome = new MigrationOutcome
        {
            State = MigrationOutcomeState.Committed,
            AppProcessId = processId,
        };

        Assert.Throws<InvalidDataException>(() => outcome.Validate());
    }

    [Fact]
    public void Outcome_RecoveryRequiredWithoutError_Throws()
    {
        var outcome = new MigrationOutcome
        {
            State = MigrationOutcomeState.RecoveryRequired,
            ProcessExitCode = 1,
        };

        Assert.Throws<InvalidDataException>(() => outcome.Validate());
    }
}
