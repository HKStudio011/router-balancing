using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Generations;

namespace router_balancing_test.Update;

/// <summary>Ràng buộc release workflow tạo đúng immutable generation mà updater production có thể validate.</summary>
public sealed class ReleaseWorkflowTests
{
    [Fact]
    public void ReleaseWorkflow_PackagesComponentLayoutAfterBinarySigning()
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows", "release.yml"));

        Assert.Contains("scripts/publish-component-package.ps1", workflow);
        Assert.DoesNotContain("scripts/publish-generation.ps1", workflow);
        Assert.Contains("-AppSource", workflow);
        Assert.Contains("-KeeperSource", workflow);
        Assert.Contains("-OwnerSource", workflow);
        Assert.Contains("-BootstrapperSource", workflow);
        Assert.Contains("router-balancing.exe", workflow);
        Assert.Contains("router-balancing.runtimeconfig.json", workflow);
        Assert.Contains("component-manifest.json", workflow);
        Assert.Contains("App/router-balancing.exe", workflow);
        Assert.Contains("App/RouterBalancing.Updater.exe", workflow);
        Assert.Contains("Keeper/RouterBalancing.Keeper.exe", workflow);
        Assert.Contains("Owner/RouterBalancing.SocketOwner.exe", workflow);
        Assert.Contains("bundle.json", workflow);
        Assert.Contains("Compress-Archive -Path \"$env:GENERATION_DIR/*\"", workflow);

        var bootstrapper = workflow.IndexOf("- name: Publish root bootstrapper", StringComparison.Ordinal);
        var signing = workflow.IndexOf("- name: Sign binaries (optional)", StringComparison.Ordinal);
        var manifest = workflow.IndexOf("- name: Build component package", StringComparison.Ordinal);
        var package = workflow.IndexOf("- name: Package zip", StringComparison.Ordinal);
        Assert.True(bootstrapper >= 0 && bootstrapper < signing,
            "The stable root bootstrapper must be published before optional signing.");
        Assert.True(signing >= 0, "Release workflow must retain optional binary signing.");
        Assert.True(manifest > signing, "Manifest hashes must be generated after optional binary signing.");
        Assert.True(package > manifest, "The signed component manifest must exist before ZIP packaging.");
    }

    [Fact]
    public void ReleaseWorkflow_ReportsPackageSizeAgainstBaseline()
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows", "release.yml"));
        var package = workflow.IndexOf("- name: Package zip", StringComparison.Ordinal);
        var report = workflow.IndexOf("- name: Report package size", StringComparison.Ordinal);

        Assert.True(package >= 0);
        Assert.True(report >= 0, "Release workflow must report package size evidence.");
        Assert.True(report > package, "Size report must run after the ZIP exists.");
        Assert.Contains("311952856", workflow);
        Assert.Contains("GITHUB_STEP_SUMMARY", workflow);
    }

    [Fact]
    public void ReleasePackage_PinsPatchedValidationDependency()
    {
        var project = File.ReadAllText(Path.Combine(FindRepoRoot(), "router-balancing", "router-balancing.csproj"));

        Assert.Contains("<PackageReference Include=\"Microsoft.Extensions.Validation\" Version=\"10.0.16\" />", project);
    }

    [Fact]
    public void AcceptanceWorkflow_UsesComponentPackageForSimulatedUpdate()
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows",
            "generational-request-acceptance.yml"));

        Assert.Contains("scripts/publish-component-package.ps1", workflow);
        Assert.DoesNotContain("scripts/publish-legacy-bridge.ps1", workflow);
        Assert.DoesNotContain("LegacyBackupSource", workflow);
    }

    [Fact]
    public void AcceptanceWorkflow_HostedRunner_DoesNotRequireInteractiveRdp()
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows",
            "generational-request-acceptance.yml"));

        Assert.Contains("DatasetExport_BeforeDuringAndAfterUpdate_IsPreservedExactlyOnce", workflow);
        Assert.Contains("StartWithWindows_UpdatedRunTargetExists", workflow);
        Assert.DoesNotContain("Invoke-InteractiveSessionAcceptance.ps1", workflow);
    }

    [Fact]
    public void ReleaseWorkflow_ReleaseTagMatchesUpdaterGenerationIdentity()
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows", "release.yml"));
        Assert.Contains("$releaseId = $packageId.TrimStart('v')", workflow);
        Assert.Contains("\"PACKAGE_ID=$packageId\"", workflow);
        Assert.Contains("router-balancing-$env:PACKAGE_ID-win.zip", workflow);

        const string releaseTag = "v1.13.1";
        var releaseId = releaseTag.TrimStart('v');
        var generation = Directory.CreateTempSubdirectory("rb-release-identity-");
        try
        {
            var payloadPaths = new[]
            {
                "App/router-balancing.exe",
                "App/hostfxr.dll",
                "App/router-balancing.runtimeconfig.json",
                "Keeper/RouterBalancing.Keeper.exe",
                "Keeper/hostfxr.dll",
                "Keeper/RouterBalancing.Keeper.runtimeconfig.json",
            };
            var files = new List<GenerationBundleFile>();
            foreach (var relative in payloadPaths)
            {
                var path = Path.Combine(generation.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, relative);
                files.Add(new GenerationBundleFile(relative,
                    Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant()));
            }
            var manifest = new GenerationBundleManifest
            {
                ReleaseId = releaseId,
                RuntimeIdentifier = "win-x64",
                ProtocolMajor = 1,
                AppEntryPoint = "App/router-balancing.exe",
                KeeperEntryPoint = "Keeper/RouterBalancing.Keeper.exe",
                Files = files,
            };
            File.WriteAllText(Path.Combine(generation.FullName, "bundle.json"), JsonSerializer.Serialize(manifest,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

            var validated = GenerationBundleManifestLoader.LoadAndValidate(
                generation.FullName, releaseId, "win-x64");
            Assert.Equal(releaseId, validated.ReleaseId);
            Assert.Throws<InvalidDataException>(() => GenerationBundleManifestLoader.LoadAndValidate(
                generation.FullName, releaseTag, "win-x64"));
        }
        finally
        {
            generation.Delete(recursive: true);
        }
    }

    [Fact]
    public void ReleaseWorkflow_BridgeSteps_AreExplicitlyGatedAndSignNestedBeforeOuter()
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows", "release.yml"));

        Assert.Contains("vars.LEGACY_BRIDGE_PACKAGE_ID", workflow);
        Assert.Contains("if: env.IS_LEGACY_BRIDGE != 'true'", workflow);
        Assert.Contains("if: env.IS_LEGACY_BRIDGE == 'true'", workflow);
        Assert.Contains("RouterBalancing.LegacyMigrationBootstrap", workflow);
        Assert.Contains("scripts/publish-legacy-bridge.ps1", workflow);
        Assert.Contains("LegacyMigration/package.zip.sig", workflow);
        Assert.Contains("LegacyBackup/v1.12.4/manifest.json", workflow);
        Assert.Contains("router-balancing.runtimeconfig.json", workflow);
        Assert.Contains("router-balancing-v1.12.4-win.zip.sig", workflow);
        Assert.Contains("scripts/Verify-ReleaseSignature.ps1", workflow);
        var verifyBackup = workflow.IndexOf("Verify-ReleaseSignature.ps1", StringComparison.Ordinal);
        var extractBackup = workflow.IndexOf("Expand-Archive", StringComparison.Ordinal);
        Assert.True(verifyBackup >= 0 && verifyBackup < extractBackup,
            "Released v1.12.4 signature must be verified before extraction.");

        var bridge = workflow.IndexOf("- name: Build legacy bridge package", StringComparison.Ordinal);
        var package = workflow.IndexOf("- name: Package zip", StringComparison.Ordinal);
        var signing = workflow.IndexOf("- name: Sign binaries (optional)", StringComparison.Ordinal);
        Assert.True(signing >= 0);
        Assert.True(bridge > signing, "Bridge composition must follow optional binary signing.");
        Assert.True(package > bridge, "Nested signature and outer manifest must exist before outer ZIP packaging.");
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
