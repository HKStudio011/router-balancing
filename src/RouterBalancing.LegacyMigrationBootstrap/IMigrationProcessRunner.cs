using System.Diagnostics;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Process boundary để test orchestration mà không launch GUI/Owner thật.</summary>
public interface IMigrationProcessRunner
{
    Task<int> RunAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken);
    Task<int> StartAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken);

    /// <summary>Start App mới và chỉ trả PID sau owned health + Dashboard/Owner-control readiness.</summary>
    Task<int> StartAppAndWaitAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken);

    /// <summary>Start legacy App và chỉ trả PID sau khi chính process đó healthy.</summary>
    Task<int> StartLegacyAndWaitAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken);
}
