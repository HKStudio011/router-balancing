using RouterBalancing.Contracts.Generations;

namespace router_balancing_test.Update;

public sealed class GenerationInstallLayoutTests
{
    [Fact]
    public void ResolveInstallRoot_StableAppDirectory_ReturnsStableInstallRoot()
    {
        var root = Directory.CreateTempSubdirectory("rb-stable-layout-");
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(root.FullName, "App")).FullName;
            Directory.CreateDirectory(Path.Combine(root.FullName, "Owner"));
            File.WriteAllText(Path.Combine(root.FullName, "bundle.json"), "{}");

            Assert.Equal(root.FullName, GenerationInstallLayout.ResolveInstallRoot(app));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
