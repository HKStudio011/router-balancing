using System.Diagnostics;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Process boundary để test orchestration mà không launch GUI/Owner thật.</summary>
public interface IMigrationProcessRunner
{
    Task<int> RunAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken);
    Task<int> StartAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken);
}
