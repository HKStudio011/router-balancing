using RouterBalancing.Core.Storage;

namespace router_balancing_test.Storage;

public sealed class WebViewRuntimeEnvironmentTests
{
    [Fact]
    public void Configure_PlacesUserDataOutsideApplicationPayload()
    {
        var runtime = Directory.CreateTempSubdirectory("rb-webview-runtime-").FullName;
        var previous = Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER");
        try
        {
            var resolved = WebViewRuntimeEnvironment.Configure(runtime);

            Assert.Equal(Path.Combine(runtime, "webview2"), resolved);
            Assert.Equal(resolved, Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER"));
            Assert.True(Directory.Exists(resolved));
            Assert.DoesNotContain(Path.Combine("App", "router-balancing.exe.WebView2"), resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", previous);
            if (Directory.Exists(runtime)) Directory.Delete(runtime, recursive: true);
        }
    }
}
