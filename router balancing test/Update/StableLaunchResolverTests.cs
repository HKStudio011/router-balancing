using System.Text.Json;
using RouterBalancing.LegacyMigrationBootstrap;

namespace router_balancing_test.Update;

public sealed class StableLaunchResolverTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-stable-launch-").FullName;
    private readonly string _stateDirectory;

    public StableLaunchResolverTests()
    {
        _stateDirectory = Path.Combine(_root, "state");
        Directory.CreateDirectory(_stateDirectory);
    }

    [Fact]
    public void Resolve_WithoutLaunchRecord_ReturnsMigrate()
    {
        var decision = StableLaunchResolver.Resolve(_root, _stateDirectory);

        Assert.Equal(StableLaunchMode.Migrate, decision.Mode);
        Assert.Null(decision.AppExecutable);
    }

    [Fact]
    public void Resolve_CurrentPayloadWithoutLaunchRecord_ReturnsRootApp()
    {
        Directory.CreateDirectory(Path.Combine(_root, "App"));
        Directory.CreateDirectory(Path.Combine(_root, "Owner"));
        var app = Path.Combine(_root, "App", "router-balancing.exe");
        File.WriteAllText(app, "app");
        File.WriteAllText(Path.Combine(_root, "Owner", "RouterBalancing.SocketOwner.exe"), "owner");

        var decision = StableLaunchResolver.Resolve(_root, _stateDirectory);

        Assert.Equal(StableLaunchMode.StableLaunch, decision.Mode);
        Assert.Equal(app, decision.AppExecutable);
        Assert.Equal(_root, decision.GenerationDirectory);
    }

    [Fact]
    public void Resolve_LegacyMigrationPackageWithCurrentPayload_ReturnsMigrate()
    {
        Directory.CreateDirectory(Path.Combine(_root, "App"));
        Directory.CreateDirectory(Path.Combine(_root, "Owner"));
        Directory.CreateDirectory(Path.Combine(_root, "LegacyMigration"));
        File.WriteAllText(Path.Combine(_root, "App", "router-balancing.exe"), "app");
        File.WriteAllText(Path.Combine(_root, "Owner", "RouterBalancing.SocketOwner.exe"), "owner");
        File.WriteAllText(Path.Combine(_root, "LegacyMigration", "metadata.json"), "{}");

        var decision = StableLaunchResolver.Resolve(_root, _stateDirectory);

        Assert.Equal(StableLaunchMode.Migrate, decision.Mode);
        Assert.Null(decision.AppExecutable);
    }

    [Fact]
    public void Resolve_CommittedRecord_ReturnsRecordedAppWithoutOwnerProbe()
    {
        var generation = CreateGeneration("1.13.5-legacy");
        WriteLaunchRecord(generation);

        var decision = StableLaunchResolver.Resolve(_root, _stateDirectory);

        Assert.Equal(StableLaunchMode.StableLaunch, decision.Mode);
        Assert.Equal(Path.Combine(generation, "App", "router-balancing.exe"), decision.AppExecutable);
        Assert.Null(decision.Error);
    }

    [Fact]
    public void Resolve_CorruptLaunchRecordWithCurrentPayload_StartsCurrentApp()
    {
        Directory.CreateDirectory(Path.Combine(_root, "App"));
        Directory.CreateDirectory(Path.Combine(_root, "Owner"));
        var app = Path.Combine(_root, "App", "router-balancing.exe");
        File.WriteAllText(app, "app");
        File.WriteAllText(Path.Combine(_root, "Owner", "RouterBalancing.SocketOwner.exe"), "owner");
        File.WriteAllText(Path.Combine(_stateDirectory, "owner-launch.json"), "{broken");

        var decision = StableLaunchResolver.Resolve(_root, _stateDirectory);

        Assert.Equal(StableLaunchMode.StableLaunch, decision.Mode);
        Assert.Equal(app, decision.AppExecutable);
        Assert.Equal(_root, decision.GenerationDirectory);
    }

    [Fact]
    public void Resolve_GenerationOutsideInstallRoot_ReturnsRecoveryRequired()
    {
        var outside = Directory.CreateTempSubdirectory("rb-outside-generation-").FullName;
        try
        {
            WriteLaunchRecord(outside);

            var decision = StableLaunchResolver.Resolve(_root, _stateDirectory);

            Assert.Equal(StableLaunchMode.RecoveryRequired, decision.Mode);
            Assert.Null(decision.AppExecutable);
            Assert.NotNull(decision.Error);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void Resolve_MalformedRecord_ReturnsRecoveryRequiredWithoutMigration()
    {
        File.WriteAllText(Path.Combine(_stateDirectory, "owner-launch.json"), "{broken");

        var decision = StableLaunchResolver.Resolve(_root, _stateDirectory);

        Assert.Equal(StableLaunchMode.RecoveryRequired, decision.Mode);
        Assert.Null(decision.AppExecutable);
        Assert.NotNull(decision.Error);
    }

    [Fact]
    public void Resolve_MissingRecordedApp_ReturnsRecoveryRequired()
    {
        var generation = Path.Combine(_root, "Generations", "1.13.5-legacy");
        WriteLaunchRecord(generation);

        var decision = StableLaunchResolver.Resolve(_root, _stateDirectory);

        Assert.Equal(StableLaunchMode.RecoveryRequired, decision.Mode);
        Assert.Null(decision.AppExecutable);
    }

    private string CreateGeneration(string releaseId)
    {
        var generation = Path.Combine(_root, "Generations", releaseId);
        Directory.CreateDirectory(Path.Combine(generation, "App"));
        Directory.CreateDirectory(Path.Combine(generation, "Owner"));
        File.WriteAllText(Path.Combine(generation, "App", "router-balancing.exe"), "app");
        File.WriteAllText(Path.Combine(generation, "Owner", "RouterBalancing.SocketOwner.exe"), "owner");
        return generation;
    }

    private void WriteLaunchRecord(string generationDirectory)
    {
        var record = new
        {
            ownerExecutablePath = Path.Combine(generationDirectory, "Owner", "RouterBalancing.SocketOwner.exe"),
            generationDirectory,
            packagePath = Path.Combine(_root, "Generations", "packages", "package.zip"),
            signaturePath = Path.Combine(_root, "Generations", "packages", "package.zip.sig"),
            publicKeyBase64 = "public-key",
            port = 5280,
            roleDirectory = Path.Combine(_stateDirectory, "runtime"),
            lanAccess = false,
        };
        File.WriteAllText(Path.Combine(_stateDirectory, "owner-launch.json"), JsonSerializer.Serialize(record));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
