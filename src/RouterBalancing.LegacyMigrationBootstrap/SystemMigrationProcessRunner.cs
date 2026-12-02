using System.Diagnostics;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Real process runner; updater output được relay để chẩn đoán lỗi migration.</summary>
public sealed class SystemMigrationProcessRunner : IMigrationProcessRunner
{
    public async Task<int> RunAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Migration process could not be started.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        Console.Write(await output);
        Console.Error.Write(await error);
        return process.ExitCode;
    }

    public Task<int> StartAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Application process could not be started.");
        return Task.FromResult(process.Id);
    }
}
