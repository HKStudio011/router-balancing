using System.Diagnostics;
using System.IO.Compression;
using RouterBalancing.Core.Update;
using static router_balancing_test.Update.LegacyReleasedUpdateAcceptanceTests;

namespace router_balancing_test.Update;

/// <summary>Baseline fresh-extract: một entry point; UI readiness theo contract product
/// (readiness-pipe ACK sau Dashboard render mà stable-launch bắt buộc trước AppStarted);
/// request/dataset. CDP DOM-check không dùng: product strip --remote-debugging-* có chủ đích
/// (AppReadinessPipe.ConfigureForProcessStart, security hardening 6e43dfc).</summary>
public sealed class ComponentFreshInstallAcceptanceTests
{
    [Fact(Explicit = true)]
    public async Task FreshExtract_RootEntry_StartsAllAndServesRequest()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Fresh install acceptance requires Windows/WebView2.");
        var package = Path.GetFullPath(Environment.GetEnvironmentVariable("ROUTER_BALANCING_COMPONENT_PACKAGE")
            ?? throw new InvalidOperationException("A generation-only candidate package is required."));
        using var fixture = new ComponentUpdateFixture();
        var datasetDirectory = Path.Combine(fixture.Root, "dataset");
        Process? app = null;
        Process? appProcess = null;
        var publicPort = 0;
        var stage = "NotStarted";
        try
        {
            ZipFile.ExtractToDirectory(package, fixture.InstallRoot);
            var rootExecutable = Path.Combine(fixture.InstallRoot, "router-balancing.exe");
            Assert.True(File.Exists(rootExecutable), $"Fresh package has no root entry point: {rootExecutable}");

            // Acceptance publish dùng Debug: AppSettingsService.Port mặc định 8417 (Release là 8317).
            publicPort = 8417;
            var start = fixture.CreateProcess(rootExecutable);
            start.Environment["ROUTER_BALANCING_LEGACY_MIGRATION_PORT"] = publicPort.ToString();
            start.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = PackageSignatureVerifier.ReleasePublicKeyBase64;
            app = Process.Start(start) ?? throw new InvalidOperationException("Cannot start fresh root entry point.");
            fixture.Track(app);
            var launched = await WaitOutcomeAsync(fixture.StateDirectory);
            Assert.Equal("Committed", launched.State);
            Assert.True(launched.AppProcessId > 0);
            TrackRootProcesses(fixture.Released);
            appProcess = Process.GetProcessById(launched.AppProcessId!.Value);
            stage = "WaitingForOwnerHealth";
            await WaitForHealthAsync(publicPort);
            // AppStarted trong outcome = readiness-pipe ACK sau Dashboard render (contract product).
            Assert.False(appProcess.HasExited);

            stage = "SendingFakeRequest";
            await using var provider = new FakeLlmProvider();
            await provider.StartAsync();
            var request = await ComponentRequestProbe.SendAsync(fixture.PersistentDataDirectory, publicPort,
                datasetDirectory, provider, TestContext.Current.CancellationToken);
            Assert.Equal(provider.ResponseMarker, request.ResponseMarker);
            Assert.False(appProcess.HasExited);
            fixture.WriteSummary("fresh-install", new Dictionary<string, object?>
            {
                ["state"] = "Passed",
                ["rootEntryPoint"] = rootExecutable,
                ["appProcessId"] = appProcess.Id,
                ["appRunning"] = !appProcess.HasExited,
                ["requestId"] = request.RequestId,
                ["responseMarker"] = request.ResponseMarker,
            });
        }
        catch (Exception ex)
        {
            fixture.WriteSummary("fresh-install", new Dictionary<string, object?>
            {
                ["state"] = "Failed",
                ["stage"] = stage,
                ["error"] = ex.ToString(),
                ["appProcessId"] = appProcess?.Id,
                ["appRunning"] = appProcess is { HasExited: false },
                ["appExitCode"] = appProcess is { HasExited: true } ? appProcess.ExitCode : null,
                ["publicPort"] = publicPort,
            });
            throw;
        }
        finally
        {
            fixture.CopyStateEvidence("fresh-install");
        }
    }
}
