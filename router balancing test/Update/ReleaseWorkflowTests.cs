namespace router_balancing_test.Update;

/// <summary>Ràng buộc release workflow tạo đúng immutable generation mà updater production có thể validate.</summary>
public sealed class ReleaseWorkflowTests
{
    [Fact]
    public void ReleaseWorkflow_PackagesCompleteGenerationAfterBinarySigning()
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows", "release.yml"));

        Assert.Contains("scripts/publish-generation.ps1", workflow);
        Assert.Contains("-AppSource", workflow);
        Assert.Contains("-KeeperSource", workflow);
        Assert.Contains("-OwnerSource", workflow);
        Assert.Contains("App/router-balancing.exe", workflow);
        Assert.Contains("App/RouterBalancing.Updater.exe", workflow);
        Assert.Contains("Keeper/RouterBalancing.Keeper.exe", workflow);
        Assert.Contains("Owner/RouterBalancing.SocketOwner.exe", workflow);
        Assert.Contains("bundle.json", workflow);
        Assert.Contains("Compress-Archive -Path \"$env:GENERATION_DIR/*\"", workflow);

        var signing = workflow.IndexOf("- name: Sign binaries (optional)", StringComparison.Ordinal);
        var manifest = workflow.IndexOf("- name: Build immutable generation bundle", StringComparison.Ordinal);
        var package = workflow.IndexOf("- name: Package zip", StringComparison.Ordinal);
        Assert.True(signing >= 0, "Release workflow must retain optional binary signing.");
        Assert.True(manifest > signing, "Manifest hashes must be generated after optional binary signing.");
        Assert.True(package > manifest, "The signed generation manifest must exist before ZIP packaging.");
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
