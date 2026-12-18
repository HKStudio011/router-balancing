using System.Diagnostics;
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
    public async Task Cleanup_DirectShadowChild_DeletesDependenciesAndShadowAfterOwnerExit()
    {
        var shadowRoot = CreateDirectory("shadow");
        var self = CreateDirectory(Path.Combine("shadow", "run"));
        var app = CreateDirectory("app");
        var updater = WriteFile(self, "RouterBalancing.Updater.exe");
        var dependency = WriteFile(self, "RouterBalancing.Updater.dll");
        var applicationFile = WriteFile(app, "router-balancing.exe");
        using var owner = Process.Start(new ProcessStartInfo
        {
            FileName = "pwsh",
            Arguments = "-NoProfile -Command \"Start-Sleep -Seconds 2\"",
            UseShellExecute = false,
        })!;

        var cleaned = UpdaterShadowCleanup.Cleanup(self, app, shadowRoot, updater,
            ownerProcessId: owner.Id, ownerStartedUtcTicks: owner.StartTime.ToUniversalTime().Ticks);

        Assert.True(cleaned);
        for (var attempt = 0; attempt < 100 && Directory.Exists(self); attempt++)
            await Task.Delay(100);
        Assert.False(Directory.Exists(self));
        Assert.False(File.Exists(dependency));
        Assert.True(File.Exists(applicationFile));
        await owner.WaitForExitAsync();
    }

    [Fact]
    public async Task Cleanup_EmptyAppDirectory_IsAllowedAndSchedulesShadowRemoval()
    {
        var shadowRoot = CreateDirectory("shadow");
        var self = CreateDirectory(Path.Combine("shadow", "run"));
        var updater = WriteFile(self, "RouterBalancing.Updater.exe");
        using var owner = Process.Start(new ProcessStartInfo
        {
            FileName = "pwsh",
            Arguments = "-NoProfile -Command \"Start-Sleep -Seconds 2\"",
            UseShellExecute = false,
        })!;

        var cleaned = UpdaterShadowCleanup.Cleanup(self, string.Empty, shadowRoot, updater,
            ownerProcessId: owner.Id, ownerStartedUtcTicks: owner.StartTime.ToUniversalTime().Ticks);

        Assert.True(cleaned);
        for (var attempt = 0; attempt < 100 && Directory.Exists(self); attempt++)
            await Task.Delay(100);
        Assert.False(Directory.Exists(self));
        await owner.WaitForExitAsync();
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
