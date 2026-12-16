using System.Diagnostics;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.Core.Update;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Restore từ copied single-file executable để root bootstrapper không giữ lock khi bị thay thế.</summary>
public sealed class LegacyRestoreWatcher(
    string installRoot,
    string stateDirectory,
    IMigrationProcessRunner processRunner,
    MigrationOutcomeStore outcomeStore,
    TimeSpan? parentExitTimeout = null)
{
    /// <summary>Launch restore copy và trả PID watcher; outcome RolledBack do watcher ghi sau restore.</summary>
    public static async Task<int> LaunchAsync(string installRoot, string stateDirectory, string? releaseId,
        IMigrationProcessRunner processRunner, CancellationToken cancellationToken,
        bool downloadPreviousPackage = false)
    {
        var restoreDirectory = Path.Combine(stateDirectory, "restore");
        Directory.CreateDirectory(restoreDirectory);
        var source = Environment.ProcessPath
            ?? throw new InvalidOperationException("Bootstrapper process path is unavailable.");
        var watcherExecutable = Path.Combine(restoreDirectory, "router-balancing.exe");
        File.Copy(source, watcherExecutable, overwrite: true);
        await TryAppendRestoreLogAsync(stateDirectory, $"WatcherCreated={watcherExecutable}\n", cancellationToken);
        var start = new ProcessStartInfo
        {
            FileName = watcherExecutable,
            WorkingDirectory = restoreDirectory,
            UseShellExecute = false,
        };
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] =
            Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY") is { Length: > 0 } persistent
                ? persistent : stateDirectory;
        start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = stateDirectory;
        using var parent = Process.GetCurrentProcess();
        var parentStartedUtcTicks = parent.StartTime.ToUniversalTime().Ticks;
        var arguments = new List<string> { "--restore", "--install-root", installRoot,
            "--state-directory", stateDirectory, "--parent-pid", Environment.ProcessId.ToString(),
            "--parent-started-utc-ticks", parentStartedUtcTicks.ToString() };
        if (releaseId is not null) arguments.AddRange(["--release-id", releaseId]);
        if (downloadPreviousPackage) arguments.AddRange(["--download-previous", "true"]);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        await LegacyRestorePending.MarkAsync(stateDirectory, cancellationToken);
        int watcherPid;
        try
        {
            watcherPid = await processRunner.StartAsync(start, cancellationToken);
        }
        catch
        {
            LegacyRestorePending.Complete(stateDirectory);
            throw;
        }
        await TryAppendRestoreLogAsync(stateDirectory, $"WatcherStarted={watcherPid}\n", cancellationToken);
        return watcherPid;
    }

    /// <summary>Pre-copy: chờ parent exit, khôi phục shipped backup rồi start legacy app.</summary>
    public Task<int> RunAsync(int parentProcessId, string? releaseId, CancellationToken cancellationToken) =>
        RunAsync(parentProcessId, null, releaseId, cancellationToken);

    /// <summary>Pre-copy: chờ parent exit khi PID và start-time khớp, rồi khôi phục shipped backup.</summary>
    public Task<int> RunAsync(int parentProcessId, long? parentStartedUtcTicks,
        string? releaseId, CancellationToken cancellationToken) =>
        RunAsync(parentProcessId, parentStartedUtcTicks, releaseId, false, cancellationToken);

    /// <summary>Chọn local pre-copy restore hoặc verified previous package cho post-copy/startup failure.</summary>
    public Task<int> RunAsync(int parentProcessId, long? parentStartedUtcTicks,
        string? releaseId, bool downloadPreviousPackage, CancellationToken cancellationToken) =>
        RunCoreAsync(parentProcessId, parentStartedUtcTicks, releaseId,
            downloadPreviousPackage ? DownloadPreviousAsync : null, cancellationToken);

    internal Task<int> RunPostCopyAsync(int parentProcessId, string? releaseId,
        Func<Func<Task<bool>>, CancellationToken, Task<ComponentUpdateOutcome>> recoverAsync,
        CancellationToken cancellationToken) =>
        RunCoreAsync(parentProcessId, null, releaseId, recoverAsync, cancellationToken);

    private async Task<int> RunCoreAsync(int parentProcessId, long? parentStartedUtcTicks, string? releaseId,
        Func<Func<Task<bool>>, CancellationToken, Task<ComponentUpdateOutcome>>? recoverAsync,
        CancellationToken cancellationToken)
    {
        var terminalRecordPersisted = false;
        try
        {
            await TryAppendRestoreLogAsync(stateDirectory, "WaitingForParent\n", cancellationToken);
            await WaitForParentExitAsync(parentProcessId, parentStartedUtcTicks, cancellationToken);
            await TryAppendRestoreLogAsync(stateDirectory, "ParentExited\n", cancellationToken);
            int? legacyPid = null;
            async Task<bool> StartLegacyAsync()
            {
                LegacyLaunchStateQuarantine.Quarantine(stateDirectory);
                await TryAppendRestoreLogAsync(stateDirectory, "GenerationalStateQuarantined\n", cancellationToken);
                var legacy = Path.Combine(installRoot, "router-balancing.exe");
                var start = new ProcessStartInfo
                {
                    FileName = legacy,
                    WorkingDirectory = installRoot,
                    UseShellExecute = false,
                };
                start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] =
                    Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY") is { Length: > 0 } persistent
                        ? persistent : stateDirectory;
                start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = stateDirectory;
                legacyPid = await processRunner.StartLegacyAndWaitAsync(start, cancellationToken);
                return true;
            }

            if (recoverAsync is null)
            {
                LegacyBackupRestorer.Restore(installRoot);
                await TryAppendRestoreLogAsync(stateDirectory, "Restored\n", cancellationToken);
                _ = await StartLegacyAsync();
            }
            else
            {
                await StopCandidateProcessesAsync(releaseId);
                var outcome = await recoverAsync(StartLegacyAsync, cancellationToken);
                if (outcome != ComponentUpdateOutcome.RolledBack)
                    throw new InvalidOperationException("Previous legacy package recovery did not become ready.");
            }
            if (legacyPid is null) throw new InvalidOperationException("Legacy App did not start.");
            await outcomeStore.WriteAsync(new MigrationOutcome
            {
                State = MigrationOutcomeState.RolledBack,
                ReleaseId = releaseId,
                GenerationDirectory = releaseId is null ? null : Path.Combine(installRoot, "Generations", releaseId),
                LegacyProcessId = legacyPid,
                Error = "Migration failed; released v1.12.4 was restored.",
                ProcessExitCode = 0,
            }, cancellationToken);
            terminalRecordPersisted = true;
            return 0;
        }
        catch (Exception ex)
        {
            await TryAppendRestoreLogAsync(stateDirectory, $"Error={ex.Message}\n", CancellationToken.None);
            terminalRecordPersisted = await WriteRecoveryAsync(releaseId, ex, cancellationToken);
            return 1;
        }
        finally
        {
            if (terminalRecordPersisted) LegacyRestorePending.Complete(stateDirectory);
        }
    }

    private async Task<ComponentUpdateOutcome> DownloadPreviousAsync(
        Func<Task<bool>> readiness, CancellationToken cancellationToken)
    {
        using var http = new HttpClient();
        if (Environment.GetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_BASE_URI") is { Length: > 0 } previousBase)
            http.BaseAddress = new Uri(previousBase);
#if DEBUG
        var publicKey = Environment.GetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_PUBLIC_KEY")
            is { Length: > 0 } overrideKey ? overrideKey : GenerationTrustedReleaseKey.PublicKeyBase64;
#else
        var publicKey = GenerationTrustedReleaseKey.PublicKeyBase64;
#endif
        var recovery = new PreviousReleaseRecovery(http, publicKey, readiness);
        return await recovery.RestoreLegacyAsync("v1.12.4", installRoot, cancellationToken);
    }

    private async Task StopCandidateProcessesAsync(string? releaseId)
    {
        if (releaseId is null) return;
        var generation = GenerationBundleManifestLoader.SafePayloadPath(
            Path.Combine(installRoot, "Generations"), releaseId);
        foreach (var relative in new[]
        {
            "App/router-balancing.exe",
            "Owner/RouterBalancing.SocketOwner.exe",
            "Keeper/RouterBalancing.Keeper.exe",
        })
        {
            var executable = GenerationBundleManifestLoader.SafePayloadPath(generation, relative);
            foreach (var process in Process.GetProcesses())
            {
                var matches = false;
                try
                {
                    if (process.HasExited) continue;
                    matches = string.Equals(process.MainModule?.FileName, executable,
                        StringComparison.OrdinalIgnoreCase);
                    if (!matches) continue;
                    var startedUtcTicks = process.StartTime.ToUniversalTime().Ticks;
                    process.Kill();
                    if (process.StartTime.ToUniversalTime().Ticks != startedUtcTicks)
                        throw new InvalidOperationException("Candidate process identity changed during cleanup.");
                    await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
                    or System.ComponentModel.Win32Exception)
                {
                    if (matches && !process.HasExited) throw;
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
    }

    private async Task WaitForParentExitAsync(int parentProcessId, long? expectedStartedUtcTicks,
        CancellationToken cancellationToken)
    {
        try
        {
            using var parent = Process.GetProcessById(parentProcessId);
            if (expectedStartedUtcTicks is not null
                && parent.StartTime.ToUniversalTime().Ticks != expectedStartedUtcTicks.Value)
                return; // PID đã được cấp lại: parent thật đã exit, không chờ process không liên quan.
            await parent.WaitForExitAsync().WaitAsync(
                parentExitTimeout ?? TimeSpan.FromMinutes(2), cancellationToken);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"Timed out waiting for parent process {parentProcessId} to exit.", ex);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // Parent đã exit trước khi watcher đọc identity là điều kiện đạt được.
        }
    }

    private static async Task TryAppendRestoreLogAsync(string stateDirectory, string message, CancellationToken cancellationToken)
    {
        try
        {
            await File.AppendAllTextAsync(Path.Combine(stateDirectory, "legacy-restore.log"), message, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Trace lỗi không được thay đổi restore/outcome hay quyền sở hữu pending marker.
        }
    }

    /// <summary>Persist RecoveryRequired/fallback và cho biết có terminal record để clear pending hay không.</summary>
    public async Task<bool> WriteRecoveryAsync(string? releaseId, Exception exception, CancellationToken cancellationToken)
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
            return true;
        }
        catch (Exception storeException)
        {
            try
            {
                Directory.CreateDirectory(stateDirectory);
                await File.WriteAllTextAsync(Path.Combine(stateDirectory, "legacy-bootstrap-recovery.log"),
                    $"RecoveryRequired\nReleaseId={releaseId}\nError={exception.Message}\nOutcomePersistenceError={storeException.Message}",
                    CancellationToken.None);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
