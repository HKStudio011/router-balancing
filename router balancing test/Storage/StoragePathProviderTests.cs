using RouterBalancing.Core.Storage;

namespace router_balancing_test.Storage;

public sealed class StoragePathProviderTests
{
    [Fact]
    public void ResolveRuntimeDirectory_UsesIndependentOverrideAndPersistentFallback()
    {
        var persistent = Path.Combine(Path.GetTempPath(), "rb-persistent");
        var runtime = Path.Combine(Path.GetTempPath(), "rb-runtime");

        Assert.Equal(Path.GetFullPath(runtime), StoragePathProvider.ResolveRuntimeDirectory(runtime, persistent));
        Assert.Equal(Path.GetFullPath(persistent), StoragePathProvider.ResolveRuntimeDirectory(null, persistent));
    }
}
