using System.Diagnostics;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Restore từ copied single-file executable để root bootstrapper không giữ lock khi bị thay thế.</summary>
public sealed class LegacyRestoreWatcher(
    string installRoot,
    string stateDirectory,
    IMigrationProcessRunner processRunner,
    MigrationOutcomeStore outcomeStore)
{
    /// <summary>Launch restore copy và trả PID watcher; outcome RolledBack do watcher ghi sau restore.</summary>
    public static async Task<int> LaunchAsync(string installRoot, string stateDirectory, string? releaseId,
        IMigrationProcessRunner processRunner, CancellationToken cancellationToken)
    {
        var restoreDirectory = Path.Combine(stateDirectory, "restore");
        Directory.CreateDirectory(restoreDirectory);
        var source = Environment.ProcessPath
            ?? throw new InvalidOperationException("Bootstrapper process path is unavailable.");
        var watcherExecutable = Path.Combine(restoreDirectory, "router-balancing.exe");
        File.Copy(source, watcherExecutable, overwrite: true);
        await File.AppendAllTextAsync(Path.Combine(stateDirectory, "legacy-restore.log"),
            $"WatcherCreated={watcherExecutable}\n", cancellationToken);
        var start = new ProcessStartInfo
        {
            FileName = watcherExecutable,
            WorkingDirectory = restoreDirectory,
            UseShellExecute = false,
        };
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = stateDirectory;
        var arguments = new List<string> { "--restore", "--install-root", installRoot,
            "--state-directory", stateDirectory, "--parent-pid", Environment.ProcessId.ToString() };
        if (releaseId is not null) arguments.AddRange(["--release-id", releaseId]);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        await LegacyRestorePending.MarkAsync(stateDirectory, cancellationToken);
        try
        {
            var watcherPid = await processRunner.StartAsync(start, cancellationToken);
            await File.AppendAllTextAsync(Path.Combine(stateDirectory, "legacy-restore.log"),
                $"WatcherStarted={watcherPid}\n", cancellationToken);
            return watcherPid;
        }
        catch
        {
            LegacyRestorePending.Complete(stateDirectory);
            throw;
        }
    }

    /// <summary>Chờ parent exit, khôi phục released hashes rồi start legacy app.</summary>
    public async Task<int> RunAsync(int parentProcessId, string? releaseId, CancellationToken cancellationToken)
    {
        var logPath = Path.Combine(stateDirectory, "legacy-restore.log");
        try
        {
            await File.AppendAllTextAsync(logPath, "WaitingForParent\n", cancellationToken);
            try
            {
                using var parent = Process.GetProcessById(parentProcessId);
                await parent.WaitForExitAsync(cancellationToken);
            }
            catch (ArgumentException)
            {
                // Parent đã exit trước khi watcher bắt đầu chờ là điều kiện đạt được.
            }

            await File.AppendAllTextAsync(logPath, "ParentExited\n", cancellationToken);
            LegacyBackupRestorer.Restore(installRoot);
            await File.AppendAllTextAsync(logPath, "Restored\n", cancellationToken);
            var legacy = Path.Combine(installRoot, "router-balancing.exe");
            var start = new ProcessStartInfo
            {
                FileName = legacy,
                WorkingDirectory = installRoot,
                UseShellExecute = false,
            };
            start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = stateDirectory;
            var legacyPid = await processRunner.StartAsync(start, cancellationToken);
            await outcomeStore.WriteAsync(new MigrationOutcome
            {
                State = MigrationOutcomeState.RolledBack,
                ReleaseId = releaseId,
                GenerationDirectory = releaseId is null ? null : Path.Combine(installRoot, "Generations", releaseId),
                LegacyProcessId = legacyPid,
                Error = "Migration failed before commit; released v1.12.4 was restored.",
                ProcessExitCode = 0,
            }, cancellationToken);
            return 0;
        }
        catch (Exception ex)
        {
            await File.AppendAllTextAsync(logPath, $"Error={ex.Message}\n", CancellationToken.None);
            return await WriteRecoveryAsync(releaseId, ex, cancellationToken);
        }
        finally
        {
            LegacyRestorePending.Complete(stateDirectory);
        }
    }

    private async Task<int> WriteRecoveryAsync(string? releaseId, Exception exception, CancellationToken cancellationToken)
    {
        try
        {
            await outcomeStore.WriteAsync(new MigrationOutcome
            {
                State = MigrationOutcomeState.RecoveryRequired,
                ReleaseId = releaseId,
                GenerationDirectory = releaseId is null ? null : Path.Combine(installRoot, "Generations", releaseId),
                Error = exception.Message,
                ProcessExitCode = 1,
            }, cancellationToken);
        }
        catch (Exception storeException)
        {
            Directory.CreateDirectory(stateDirectory);
            await File.WriteAllTextAsync(Path.Combine(stateDirectory, "legacy-bootstrap-recovery.log"),
                $"RecoveryRequired\nReleaseId={releaseId}\nError={exception.Message}\nOutcomePersistenceError={storeException.Message}",
                CancellationToken.None);
        }
        return 1;
    }
}
