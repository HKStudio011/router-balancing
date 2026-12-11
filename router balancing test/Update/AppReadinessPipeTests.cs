using System.Diagnostics;
using System.Runtime.Versioning;
using RouterBalancing.Contracts.Readiness;

namespace router_balancing_test.Update;

[SupportedOSPlatform("windows")]
public sealed class AppReadinessPipeTests
{
    [Fact]
    public async Task PublishAndWait_RoundTripsProcessIdentityAndNonce()
    {
        using var process = Process.GetCurrentProcess();
        var launch = AppReadinessLaunch.Create();

        var publication = AppReadinessPipe.PublishAsync(launch, process,
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var acknowledgement = await AppReadinessPipe.WaitForAcknowledgementAsync(launch, process,
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await publication;

        Assert.Equal(process.Id, acknowledgement.ProcessId);
        Assert.Equal(process.StartTime.ToUniversalTime().Ticks, acknowledgement.ProcessStartedUtcTicks);
        Assert.Equal(launch.Nonce, acknowledgement.Nonce);
        Assert.Equal("Running", acknowledgement.Status);
    }

    [Fact]
    public async Task Wait_WhenNonceDoesNotMatch_RejectsAcknowledgement()
    {
        using var process = Process.GetCurrentProcess();
        var launch = AppReadinessLaunch.Create();
        var wrongLaunch = launch with { Nonce = AppReadinessLaunch.Create().Nonce };
        var publication = AppReadinessPipe.PublishAsync(launch, process,
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidDataException>(() => AppReadinessPipe.WaitForAcknowledgementAsync(
            wrongLaunch, process, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await publication;
    }

    [Fact]
    public async Task Wait_WhenProcessIdentityDoesNotMatch_RejectsAcknowledgement()
    {
        using var publisher = Process.GetCurrentProcess();
        var start = new ProcessStartInfo { FileName = "pwsh", UseShellExecute = false };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("Start-Sleep -Seconds 30");
        using var other = Process.Start(start) ?? throw new InvalidOperationException("Cannot start identity fixture.");
        var launch = AppReadinessLaunch.Create();
        try
        {
            var publication = AppReadinessPipe.PublishAsync(launch, publisher,
                TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            await Assert.ThrowsAsync<InvalidDataException>(() => AppReadinessPipe.WaitForAcknowledgementAsync(
                launch, other, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            await publication;
        }
        finally
        {
            if (!other.HasExited) other.Kill(entireProcessTree: true);
            await other.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Wait_WhenPublisherNeverArrives_TimesOut()
    {
        using var process = Process.GetCurrentProcess();
        var launch = AppReadinessLaunch.Create();

        await Assert.ThrowsAsync<TimeoutException>(() => AppReadinessPipe.WaitForAcknowledgementAsync(
            launch, process, TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Wait_WhenCallerCancels_PropagatesCancellation()
    {
        using var process = Process.GetCurrentProcess();
        var launch = AppReadinessLaunch.Create();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AppReadinessPipe.WaitForAcknowledgementAsync(launch, process,
                TimeSpan.FromSeconds(30), cancellation.Token));
    }

    [Fact]
    public async Task Publish_WhenClientNeverConnects_TimesOutAndClosesServer()
    {
        using var process = Process.GetCurrentProcess();
        var launch = AppReadinessLaunch.Create();

        await Assert.ThrowsAsync<TimeoutException>(() => AppReadinessPipe.PublishAsync(launch, process,
            TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ConfigureForProcessStart_UsesEnvironmentWithoutShellOrCdp()
    {
        using var process = Process.GetCurrentProcess();
        var launch = AppReadinessLaunch.Create();
        var start = new ProcessStartInfo { UseShellExecute = true };
        start.Environment["WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"] =
            "--disable-features=msSmartScreen --remote-debugging-port=12345 --foo";

        AppReadinessPipe.ConfigureForProcessStart(start, launch);

        Assert.False(start.UseShellExecute);
        Assert.Equal(launch.PipeName, start.Environment["ROUTER_BALANCING_READINESS_PIPE"]);
        Assert.Equal(launch.Nonce, start.Environment["ROUTER_BALANCING_READINESS_NONCE"]);
        Assert.Equal("--disable-features=msSmartScreen --foo",
            start.Environment["WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"]);
    }
}
