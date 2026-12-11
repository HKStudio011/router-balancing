using System.Diagnostics;
using RouterBalancing.Contracts.Readiness;

namespace router_balancing_test.Update;

/// <summary>Compatibility wrapper cho acceptance probe; production dùng cùng LegacyAppReadiness.</summary>
internal static class WebViewReadinessProbe
{
    public static void ConfigureForProcessStart(ProcessStartInfo start, int debugPort) =>
        LegacyAppReadiness.ConfigureForProcessStart(start, debugPort);

    public static async Task<WebViewReadinessResult> WaitForDashboardAsync(int debugPort,
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var result = await LegacyAppReadiness.WaitForDashboardAsync(debugPort, timeout, cancellationToken);
        return new WebViewReadinessResult(result.BodyText, result.PageWebSocketUrl);
    }

    internal static bool IsDashboardReady(string? bodyText) =>
        LegacyAppReadiness.IsDashboardReady(bodyText);
}

internal sealed record WebViewReadinessResult(string BodyText, string PageWebSocketUrl);
