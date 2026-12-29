using router_balancing.Services;

namespace router_balancing_test.Update;

/// <summary>
/// Flat/stable install (v1.13.6 bridge, App/Owner/Keeper + bundle.json ở install root)
/// KHÔNG có RouterBalancing.Updater.exe ở install root — updater được publish cạnh app exe
/// (App\RouterBalancing.Updater.exe). RunInitialMigrationAsync phải resolve updater theo
/// app directory, nếu không mọi button-update từ layout flat đều fail "file not found".
/// </summary>
public sealed class InitialMigrationUpdaterResolutionTests
{
    private static string CreateLayout(bool updaterBesideApp, bool updaterAtRoot)
    {
        var root = Directory.CreateTempSubdirectory("rb-updater-resolve-");
        var appDir = Path.Combine(root.FullName, "App");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(Path.Combine(root.FullName, "Owner"));
        File.WriteAllText(Path.Combine(root.FullName, "bundle.json"), "{}");
        if (updaterBesideApp)
            File.WriteAllText(Path.Combine(appDir, "RouterBalancing.Updater.exe"), "fake");
        if (updaterAtRoot)
            File.WriteAllText(Path.Combine(root.FullName, "RouterBalancing.Updater.exe"), "fake");
        return root.FullName;
    }

    [Fact]
    public void FlatLayout_UpdaterBesideAppOnly_ReturnsAppUpdater()
    {
        var root = CreateLayout(updaterBesideApp: true, updaterAtRoot: false);
        try
        {
            var appBase = Path.Combine(root, "App") + Path.DirectorySeparatorChar;
            var resolved = GenerationalUpdateLauncher.ResolveInitialMigrationUpdaterPath(appBase, root);
            Assert.Equal(Path.Combine(root, "App", "RouterBalancing.Updater.exe"), resolved);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void UpdaterAtRoot_Present_ReturnsRootUpdater()
    {
        var root = CreateLayout(updaterBesideApp: false, updaterAtRoot: true);
        try
        {
            var appBase = Path.Combine(root, "App") + Path.DirectorySeparatorChar;
            var resolved = GenerationalUpdateLauncher.ResolveInitialMigrationUpdaterPath(appBase, root);
            Assert.Equal(Path.Combine(root, "RouterBalancing.Updater.exe"), resolved);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void UpdaterMissing_ThrowsFileNotFoundException()
    {
        var root = CreateLayout(updaterBesideApp: false, updaterAtRoot: false);
        try
        {
            var appBase = Path.Combine(root, "App") + Path.DirectorySeparatorChar;
            Assert.Throws<FileNotFoundException>(() =>
                GenerationalUpdateLauncher.ResolveInitialMigrationUpdaterPath(appBase, root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
