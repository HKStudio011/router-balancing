using System.Diagnostics;
using System.Text;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Real process runner; output được relay mà không chờ EOF từ cây Owner/Keeper.</summary>
public sealed class SystemMigrationProcessRunner : IMigrationProcessRunner
{
    public async Task<int> RunAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        // Migration Owner/Keeper sống lâu hơn updater; redirect ở đây giữ reader threads
        // chờ descendants và làm bootstrapper chậm thoát. Các operation khác vẫn capture logs.
        var captureOutput = !startInfo.ArgumentList.Contains("--migrate-legacy");
        startInfo.RedirectStandardOutput = captureOutput;
        startInfo.RedirectStandardError = captureOutput;
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data is not null) lock (stdout) stdout.AppendLine(args.Data);
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not null) lock (stderr) stderr.AppendLine(args.Data);
        };
        if (!process.Start()) throw new InvalidOperationException("Migration process could not be started.");
        if (captureOutput)
        {
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        while (!process.HasExited) await Task.Delay(50, cancellationToken);

        string output = string.Empty;
        string error = string.Empty;
        if (captureOutput)
        {
            lock (stdout) output = stdout.ToString();
            lock (stderr) error = stderr.ToString();
        }
        if (startInfo.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] is { Length: > 0 } stateDirectory)
        {
            Directory.CreateDirectory(stateDirectory);
            await File.AppendAllTextAsync(Path.Combine(stateDirectory, "legacy-updater.log"),
                $"ExitCode={process.ExitCode}\nSTDOUT\n{output}\nSTDERR\n{error}\n", cancellationToken);
        }
        Console.Write(output);
        Console.Error.Write(error);
        return process.ExitCode;
    }

    public Task<int> StartAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Application process could not be started.");
        return Task.FromResult(process.Id);
    }
}
