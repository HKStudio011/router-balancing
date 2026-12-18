using System.Diagnostics;
using System.Runtime.Versioning;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Compatibility wrapper cho owned-health implementation dùng chung với Updater.</summary>
[SupportedOSPlatform("windows")]
public static class LegacyProcessReadiness
{
    /// <inheritdoc cref="RouterBalancing.Contracts.Readiness.LegacyProcessReadiness.WaitAsync" />
    public static Task WaitAsync(Process process, TimeSpan timeout, CancellationToken cancellationToken) =>
        RouterBalancing.Contracts.Readiness.LegacyProcessReadiness.WaitAsync(process, timeout, cancellationToken);

    internal static IEnumerable<int> GetListeningPorts(int processId) =>
        RouterBalancing.Contracts.Readiness.LegacyProcessReadiness.GetListeningPorts(processId);
}
