using System.Diagnostics;
using System.Text.Json;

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

    [Fact]
    public void LegacyMigrationBootstrapProject_UsesExistingApplicationIcon()
    {
        var repoRoot = FindRepoRoot();
        var projectPath = Path.Combine(repoRoot, "src", "RouterBalancing.LegacyMigrationBootstrap",
            "RouterBalancing.LegacyMigrationBootstrap.csproj");
        var iconPath = Path.Combine(repoRoot, "router-balancing", "Resources", "AppIcon", "appicon.ico");

        Assert.True(File.Exists(projectPath), $"Missing project: {projectPath}");
        Assert.True(File.Exists(iconPath), $"Missing application icon: {iconPath}");
        var project = File.ReadAllText(projectPath);
        var expectedIconPath = Path.GetRelativePath(
            Path.GetDirectoryName(projectPath)!, iconPath);
        Assert.Contains("<ApplicationIcon", project);
        Assert.Contains(expectedIconPath, project);
    }

    [Fact]
    public async Task AppProject_DoesNotPublishViteDevelopmentFiles()
    {
        var repoRoot = FindRepoRoot();
        var project = Path.Combine(repoRoot, "router-balancing", "router-balancing.csproj");
        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = repoRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("msbuild");
        start.ArgumentList.Add(project);
        start.ArgumentList.Add("-p:TargetFramework=net10.0-windows10.0.19041.0");
        start.ArgumentList.Add("-getItem:Content");
        start.ArgumentList.Add("-getItem:None");

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Cannot start dotnet msbuild.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);

        using var document = JsonDocument.Parse(await stdout);
        var violations = new List<string>();
        if (document.RootElement.TryGetProperty("Items", out var items))
        {
            foreach (var itemKind in new[] { "Content", "None" })
            {
                if (!items.TryGetProperty(itemKind, out var evaluatedItems))
                    continue;
                foreach (var item in evaluatedItems.EnumerateArray())
                {
                    var identity = item.TryGetProperty("Identity", out var value)
                        ? value.GetString()
                        : null;
                    if (identity is null
                        || !identity.StartsWith("vite-project", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (item.TryGetProperty("CopyToOutputDirectory", out _)
                        || item.TryGetProperty("CopyToPublishDirectory", out _))
                        violations.Add(identity);
                }
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void LegacyMigrationBootstrap_PublishesGuiSubsystem()
    {
        var repoRoot = FindRepoRoot();
        var project = Path.Combine(repoRoot, "src", "RouterBalancing.LegacyMigrationBootstrap",
            "RouterBalancing.LegacyMigrationBootstrap.csproj");
        var output = Directory.CreateTempSubdirectory("rb-bootstrap-subsystem-");
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = repoRoot,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("publish");
            start.ArgumentList.Add(project);
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("Release");
            start.ArgumentList.Add("-r");
            start.ArgumentList.Add("win-x64");
            start.ArgumentList.Add("--self-contained");
            start.ArgumentList.Add("-o");
            start.ArgumentList.Add(output.FullName);

            using var process = Process.Start(start)
                ?? throw new InvalidOperationException("Cannot start dotnet publish.");
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);

            var executable = Path.Combine(output.FullName, "router-balancing.exe");
            Assert.True(File.Exists(executable), "Published root entry point is missing.");
            Assert.Equal(2, ReadPeSubsystem(executable));
        }
        finally
        {
            output.Delete(recursive: true);
        }
    }

    private static int ReadPeSubsystem(string executable)
    {
        using var stream = File.OpenRead(executable);
        using var reader = new BinaryReader(stream);
        stream.Position = 0x3C;
        var peOffset = reader.ReadInt32();
        stream.Position = peOffset + 24 + 68;
        return reader.ReadUInt16();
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
