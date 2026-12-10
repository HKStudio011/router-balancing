using RouterBalancing.Updater;

namespace router_balancing_test.Update;

public sealed class UpdaterShadowCleanupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-shadow-cleanup-").FullName;

    [Fact]
    public void Cleanup_OutsideShadowRoot_DoesNotDeleteOrRenameAnything()
    {
        var self = CreateDirectory("install");
        var app = CreateDirectory("app");
        var shadowRoot = CreateDirectory("shadow");
        var updater = WriteFile(self, "RouterBalancing.Updater.exe");
        var dependency = WriteFile(self, "RouterBalancing.Updater.dll");

        var cleaned = UpdaterShadowCleanup.Cleanup(self, app, shadowRoot, updater);

        Assert.False(cleaned);
        Assert.True(File.Exists(updater));
        Assert.True(File.Exists(dependency));
        Assert.False(File.Exists(updater + ".old"));
    }

    [Fact]
    public void Cleanup_NestedDirectoryUnderShadowRoot_IsRejected()
    {
        var shadowRoot = CreateDirectory("shadow");
        var self = CreateDirectory(Path.Combine("shadow", "run", "nested"));
        var app = CreateDirectory("app");
        var updater = WriteFile(self, "RouterBalancing.Updater.exe");

        var cleaned = UpdaterShadowCleanup.Cleanup(self, app, shadowRoot, updater);

        Assert.False(cleaned);
        Assert.True(File.Exists(updater));
        Assert.False(File.Exists(updater + ".old"));
    }

    [Fact]
    public void Cleanup_WhenSelfIsApplicationDirectory_IsRejected()
    {
        var shadowRoot = CreateDirectory("shadow");
        var self = CreateDirectory(Path.Combine("shadow", "run"));
        var updater = WriteFile(self, "RouterBalancing.Updater.exe");

        var cleaned = UpdaterShadowCleanup.Cleanup(self, self, shadowRoot, updater);

        Assert.False(cleaned);
        Assert.True(File.Exists(updater));
        Assert.False(File.Exists(updater + ".old"));
    }

    [Fact]
    public void Cleanup_DirectShadowChild_DeletesDependenciesAndRenamesOnlyUpdaterExe()
    {
        var shadowRoot = CreateDirectory("shadow");
        var self = CreateDirectory(Path.Combine("shadow", "run"));
        var app = CreateDirectory("app");
        var updater = WriteFile(self, "RouterBalancing.Updater.exe");
        var dependency = WriteFile(self, "RouterBalancing.Updater.dll");
        var applicationFile = WriteFile(app, "router-balancing.exe");

        var cleaned = UpdaterShadowCleanup.Cleanup(self, app, shadowRoot, updater);

        Assert.True(cleaned);
        Assert.False(File.Exists(updater));
        Assert.True(File.Exists(updater + ".old"));
        Assert.False(File.Exists(dependency));
        Assert.True(File.Exists(applicationFile));
    }

    private string CreateDirectory(string relative) =>
        Directory.CreateDirectory(Path.Combine(_root, relative)).FullName;

    private static string WriteFile(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, "payload");
        return path;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
