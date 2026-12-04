namespace router_balancing_test.Contracts;

/// <summary>
/// Xác minh topology ba project mới trước khi tách Socket Owner/Keeper khỏi app hiện tại.
/// </summary>
public sealed class ProjectTopologyTests
{
    [Fact]
    public void ContractsProject_IsConfiguredForProtobufGeneration()
    {
        var projectPath = Path.Combine(FindRepoRoot(), "src", "RouterBalancing.Contracts",
            "RouterBalancing.Contracts.csproj");

        Assert.True(File.Exists(projectPath), $"Missing project: {projectPath}");
        var project = File.ReadAllText(projectPath);
        Assert.Contains("Google.Protobuf", project);
        Assert.Contains("Grpc.Tools", project);
        Assert.Contains("Grpc.Core.Api", project);
        Assert.Contains("Protos", project);
        Assert.Contains("ProtoRoot=\"Protos\"", project);
    }

    [Fact]
    public void SocketOwnerAndKeeperProjects_AreDeclaredInSolutionAndTests()
    {
        var repoRoot = FindRepoRoot();
        var ownerPath = Path.Combine(repoRoot, "src", "RouterBalancing.SocketOwner",
            "RouterBalancing.SocketOwner.csproj");
        var keeperPath = Path.Combine(repoRoot, "src", "RouterBalancing.Keeper",
            "RouterBalancing.Keeper.csproj");

        Assert.True(File.Exists(ownerPath), $"Missing project: {ownerPath}");
        Assert.True(File.Exists(keeperPath), $"Missing project: {keeperPath}");

        var solution = File.ReadAllText(Path.Combine(repoRoot, "router-balancing.slnx"));
        Assert.Contains("src/RouterBalancing.Contracts/RouterBalancing.Contracts.csproj", solution);
        Assert.Contains("src/RouterBalancing.SocketOwner/RouterBalancing.SocketOwner.csproj", solution);
        Assert.Contains("src/RouterBalancing.Keeper/RouterBalancing.Keeper.csproj", solution);

        var testProject = File.ReadAllText(Path.Combine(repoRoot, "router balancing test",
            "router balancing test.csproj"));
        Assert.Contains("RouterBalancing.Contracts.csproj", testProject);
        Assert.Contains("RouterBalancing.SocketOwner.csproj", testProject);
        Assert.Contains("RouterBalancing.Keeper.csproj", testProject);
    }

    [Fact]
    public void ConnectionProjects_UseRequiredBuildDefaults()
    {
        var repoRoot = FindRepoRoot();
        var projects = new[]
        {
            Path.Combine(repoRoot, "src", "RouterBalancing.Contracts", "RouterBalancing.Contracts.csproj"),
            Path.Combine(repoRoot, "src", "RouterBalancing.SocketOwner", "RouterBalancing.SocketOwner.csproj"),
            Path.Combine(repoRoot, "src", "RouterBalancing.Keeper", "RouterBalancing.Keeper.csproj"),
        };

        foreach (var projectPath in projects)
        {
            Assert.True(File.Exists(projectPath), $"Missing project: {projectPath}");
            var project = File.ReadAllText(projectPath);
            Assert.Contains("<TargetFramework>net10.0</TargetFramework>", project);
            Assert.Contains("<ImplicitUsings>enable</ImplicitUsings>", project);
            Assert.Contains("<Nullable>enable</Nullable>", project);
        }

        foreach (var projectPath in projects.Skip(1))
        {
            Assert.Contains("<OutputType>Exe</OutputType>", File.ReadAllText(projectPath));
        }
    }

    [Fact]
    public void ProtoContracts_ArePresentAndVersioned()
    {
        var protoDirectory = Path.Combine(FindRepoRoot(), "src", "RouterBalancing.Contracts", "Protos");
        var requestPath = Path.Combine(protoDirectory, "keeper-request.proto");
        var controlPath = Path.Combine(protoDirectory, "generation-control.proto");

        Assert.True(File.Exists(requestPath), $"Missing contract: {requestPath}");
        Assert.True(File.Exists(controlPath), $"Missing contract: {controlPath}");

        foreach (var path in new[] { requestPath, controlPath })
        {
            var proto = File.ReadAllText(path);
            Assert.Contains("syntax = \"proto3\";", proto);
            Assert.Contains("package routerbalancing.keeper.v1;", proto);
            Assert.Contains("option csharp_namespace = \"RouterBalancing.Contracts.Keeper.V1\";", proto);
        }

        Assert.Contains("service KeeperRequestService", File.ReadAllText(requestPath));
        Assert.Contains("service KeeperControlService", File.ReadAllText(controlPath));
    }

    [Fact]
    public void LegacyMigrationBootstrapProject_UsesSingleFileLegacyEntryPoint()
    {
        var repoRoot = FindRepoRoot();
        const string relativeProject = "src/RouterBalancing.LegacyMigrationBootstrap/RouterBalancing.LegacyMigrationBootstrap.csproj";
        var projectPath = Path.Combine(repoRoot, relativeProject);

        Assert.True(File.Exists(projectPath), $"Missing project: {projectPath}");
        var project = File.ReadAllText(projectPath);
        Assert.Contains("<AssemblyName>router-balancing</AssemblyName>", project);
        Assert.Contains("<RuntimeIdentifier>win-x64</RuntimeIdentifier>", project);
        Assert.Contains("<SelfContained Condition=\"'$(Configuration)' == 'Release'\">true</SelfContained>", project);
        Assert.Contains("<PublishSingleFile>true</PublishSingleFile>", project);
        Assert.Contains("<IncludeNativeLibrariesForSelfExtract>true</IncludeNativeLibrariesForSelfExtract>", project);
        Assert.Contains(relativeProject, File.ReadAllText(Path.Combine(repoRoot, "router-balancing.slnx")));
        Assert.Contains("RouterBalancing.LegacyMigrationBootstrap.csproj", File.ReadAllText(
            Path.Combine(repoRoot, "router balancing test", "router balancing test.csproj")));
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null
               && !File.Exists(Path.Combine(directory.FullName, "router-balancing.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("Cannot locate router-balancing.slnx.");
    }
}
