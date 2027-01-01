using System.Diagnostics;
using System.Text.Json;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Storage;
using RouterBalancing.Core.Update;
using RouterBalancing.SocketOwner.ControlPlane;

namespace router_balancing.Services;

/// <summary>Chạy generation updater và để Owner điều phối handoff mà không quit UI.</summary>
public sealed class GenerationalUpdateLauncher : IGenerationalUpdateLauncher
{
    private readonly IAppSettingsService? _appSettings;

    public GenerationalUpdateLauncher(IAppSettingsService? appSettings = null) => _appSettings = appSettings;

    internal (int Port, bool LanAccess) ResolveConnectionSettings() =>
        (_appSettings?.Port ?? 5280, _appSettings?.LanAccess == true);

    private async Task<bool> RunInitialMigrationAsync(string zipPath, string releaseId)
    {
        var installRoot = RouterBalancing.Contracts.Generations.GenerationInstallLayout
            .ResolveInstallRoot(AppContext.BaseDirectory);
        var generationDirectory = Path.Combine(installRoot, "Generations", releaseId);
        var updater = ResolveInitialMigrationUpdaterPath(AppContext.BaseDirectory, installRoot);
        var ownerExe = Path.Combine(generationDirectory, "Owner", "RouterBalancing.SocketOwner.exe");
        var stage = new ProcessStartInfo { FileName = updater, UseShellExecute = false, CreateNoWindow = true };
        stage.ArgumentList.Add("--generation");
        stage.ArgumentList.Add("--zip");
        stage.ArgumentList.Add(zipPath);
        stage.ArgumentList.Add("--signature");
        stage.ArgumentList.Add(zipPath + ".sig");
        stage.ArgumentList.Add("--public-key");
        stage.ArgumentList.Add(PackageSignatureVerifier.ReleasePublicKeyBase64);
        stage.ArgumentList.Add("--release-id");
        stage.ArgumentList.Add(releaseId);
        stage.ArgumentList.Add("--staging-root");
        stage.ArgumentList.Add(Path.Combine(installRoot, "Generations", "staging"));
        stage.ArgumentList.Add("--generations-root");
        stage.ArgumentList.Add(Path.Combine(installRoot, "Generations"));
        using (var stageProcess = Process.Start(stage)
            ?? throw new InvalidOperationException("Generation staging could not be started."))
        {
            await WaitForProcessExitAsync(stageProcess, TimeSpan.FromMinutes(2));
            if (stageProcess.ExitCode != 0) return false;
        }
        var start = new ProcessStartInfo { FileName = updater, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--migrate-legacy");
        start.ArgumentList.Add("--legacy-dir");
        start.ArgumentList.Add(installRoot);
        start.ArgumentList.Add("--generation-dir");
        start.ArgumentList.Add(generationDirectory);
        start.ArgumentList.Add("--package");
        start.ArgumentList.Add(zipPath);
        start.ArgumentList.Add("--signature");
        start.ArgumentList.Add(zipPath + ".sig");
        start.ArgumentList.Add("--public-key");
        start.ArgumentList.Add(ReleasePublicKey());
        start.ArgumentList.Add("--release-id");
        start.ArgumentList.Add(releaseId);
        start.ArgumentList.Add("--port");
        start.ArgumentList.Add("5280");
        start.ArgumentList.Add("--owner-exe");
        start.ArgumentList.Add(ownerExe);
        start.ArgumentList.Add("--state-directory");
        start.ArgumentList.Add(StoragePathProvider.GetRuntimeDirectory());
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Legacy migration could not be started.");
        await WaitForProcessExitAsync(process, TimeSpan.FromMinutes(2));
        if (process.ExitCode != 0) return false;
        StartApplicationAfterCurrentExit(generationDirectory);
        return true;
    }

    /// <summary>
    /// Updater được publish cạnh app exe trong mọi layout hiện hành (flat: <c>App\</c>,
    /// generation: <c>Generations\&lt;id&gt;\App\</c>) — install root chỉ chứa launcher.
    /// Trỏ vào install root làm button-update từ layout flat (v1.13.6) fail
    /// "file not found" trong RunInitialMigrationAsync.
    /// </summary>
    internal static string ResolveInitialMigrationUpdaterPath(string appBaseDirectory, string installRoot)
    {
        var besideApp = Path.Combine(appBaseDirectory, "RouterBalancing.Updater.exe");
        if (File.Exists(besideApp)) return besideApp;

        var atRoot = Path.Combine(installRoot, "RouterBalancing.Updater.exe");
        if (File.Exists(atRoot)) return atRoot;

        throw new FileNotFoundException(
            "RouterBalancing.Updater.exe was not found next to the app or at the install root.", besideApp);
    }

    private static void StartApplicationAfterCurrentExit(string generationDirectory)
    {
        var appDirectory = Path.Combine(generationDirectory, "App");
        var executable = Path.Combine(appDirectory, "router-balancing.exe");
        var command = $"while (Get-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue) " +
            "{ Start-Sleep -Milliseconds 200 }; " +
            $"Start-Process -FilePath '{executable.Replace("'", "''")}' " +
            $"-WorkingDirectory '{appDirectory.Replace("'", "''")}'";
        _ = Process.Start(new ProcessStartInfo
        {
            FileName = "pwsh",
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "-NoProfile", "-Command", command },
        });
    }

    internal static async Task<RouterBalancing.Contracts.Owner.V1.HandoffSnapshot> WaitForCommitAsync(
        IOwnerHandoffClient owner, TimeSpan? timeout = null)
    {
        using var deadline = new CancellationTokenSource(timeout ?? TimeSpan.FromMinutes(2));
        try
        {
            while (true)
            {
                // WaitAsync giữ deadline ngay cả khi transport/fake không tôn trọng cancellation token.
                var snapshot = await owner.GetHandoffAsync(deadline.Token).WaitAsync(deadline.Token);
                if (snapshot.State == "Committed") return snapshot;
                if (snapshot.State is "Aborted" or "Faulted" or "RecoveryRequired")
                    throw new InvalidOperationException($"Handoff failed: {snapshot.State} {SensitiveDataRedactor.Redact(snapshot.FailureReason)}");
                await Task.Delay(100, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            try
            {
                var acknowledgement = await owner.CancelHandoffAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(10));
                return await WaitForCancellationOutcomeAsync(owner, acknowledgement.Accepted);
            }
            catch (Exception ex) when (ex is not TimeoutException && ex is not InvalidOperationException)
            {
                throw new TimeoutException("Handoff timed out and cancellation could not be confirmed.", ex);
            }
        }
    }

    private static async Task<RouterBalancing.Contracts.Owner.V1.HandoffSnapshot> WaitForCancellationOutcomeAsync(
        IOwnerHandoffClient owner, bool accepted)
    {
        using var confirmation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            while (true)
            {
                var snapshot = await owner.GetHandoffAsync(confirmation.Token).WaitAsync(confirmation.Token);
                if (snapshot.State == "Committed") return snapshot;
                if (!accepted) throw new TimeoutException("Handoff cancellation was not accepted by Owner.");
                if (snapshot.State == "Aborted")
                    throw new TimeoutException("Handoff did not commit before the deadline and was rolled back.");
                if (snapshot.State is "Faulted" or "RecoveryRequired")
                    throw new InvalidOperationException($"Handoff rollback failed: {snapshot.State} {SensitiveDataRedactor.Redact(snapshot.FailureReason)}");
                await Task.Delay(50, confirmation.Token);
            }
        }
        catch (OperationCanceledException) when (confirmation.IsCancellationRequested)
        {
            throw new TimeoutException("Handoff rollback could not be confirmed before the confirmation deadline.");
        }
    }

    internal static async Task WaitForProcessExitAsync(Process process, TimeSpan timeout)
    {
        try
        {
            await process.WaitForExitAsync().WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            throw new TimeoutException($"Updater process {process.Id} did not exit within {timeout}.");
        }
    }

    private readonly string _launchSettingsPath = Path.Combine(
        StoragePathProvider.GetRuntimeDirectory(), "owner-launch.json");

    /// <inheritdoc/>
    public async Task<bool> PrepareAsync(string zipPath, string releaseId)
    {
        OwnerControlClientFactory.OwnerLaunchSettings settings;
        if (!File.Exists(_launchSettingsPath))
        {
            var stableRoot = RouterBalancing.Contracts.Generations.GenerationInstallLayout
                .ResolveInstallRoot(AppContext.BaseDirectory);
            if (!File.Exists(Path.Combine(stableRoot, "component-manifest.json")))
                return await RunInitialMigrationAsync(zipPath, releaseId);
            var connection = ResolveConnectionSettings();
            settings = new OwnerControlClientFactory.OwnerLaunchSettings(
                Path.Combine(stableRoot, "Owner", "RouterBalancing.SocketOwner.exe"), stableRoot,
                zipPath, zipPath + ".sig", ReleasePublicKey(), connection.Port,
                Path.Combine(StoragePathProvider.GetRuntimeDirectory(), "runtime"),
                LanAccess: connection.LanAccess, CurrentPayload: true);
        }
        else
        {
            settings = OwnerControlClientFactory.ParseLaunchSettings(
                await File.ReadAllTextAsync(_launchSettingsPath));
        }
        var generationsRoot = settings.CurrentPayload
            ? settings.GenerationDirectory
            : Directory.GetParent(settings.GenerationDirectory)?.FullName
                ?? throw new InvalidOperationException("Generation directory has no parent.");
        var stagingRoot = Path.Combine(settings.RoleDirectory, "update-staging");
        var progress = UpdateProgressReporter.ForRoleDirectory(settings.RoleDirectory);
        progress.Report("Verification");
        var prepared = PackageUpdateSupervisor.Prepare(zipPath, zipPath + ".sig", releaseId, stagingRoot,
            ReleasePublicKey());
        progress.Report("Extraction");
        var start = CreateSupervisorStartInfo(prepared.ExecutablePath, prepared.WorkingDirectory);
        start.ArgumentList.Add("--supervise");
        start.ArgumentList.Add("--zip");
        start.ArgumentList.Add(zipPath);
        start.ArgumentList.Add("--signature");
        start.ArgumentList.Add(zipPath + ".sig");
        start.ArgumentList.Add("--public-key");
        start.ArgumentList.Add(ReleasePublicKey());
        start.ArgumentList.Add("--release-id");
        start.ArgumentList.Add(releaseId);
        start.ArgumentList.Add("--staging-root");
        start.ArgumentList.Add(stagingRoot);
        start.ArgumentList.Add("--generations-root");
        start.ArgumentList.Add(generationsRoot);
        start.ArgumentList.Add("--owner-role-directory");
        start.ArgumentList.Add(settings.RoleDirectory);
        start.ArgumentList.Add("--current-payload-root");
        start.ArgumentList.Add(settings.GenerationDirectory);
        start.ArgumentList.Add("--public-port");
        start.ArgumentList.Add(settings.Port.ToString());
        start.ArgumentList.Add("--data-directory");
        start.ArgumentList.Add(StoragePathProvider.GetDataDirectory());
        start.ArgumentList.Add("--runtime-directory");
        start.ArgumentList.Add(StoragePathProvider.GetRuntimeDirectory());
        start.ArgumentList.Add("--lan-access");
        start.ArgumentList.Add(settings.LanAccess.ToString());
        using var currentApp = Process.GetCurrentProcess();
        start.ArgumentList.Add("--old-app-pid");
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        start.ArgumentList.Add("--old-app-started-utc-ticks");
        start.ArgumentList.Add(currentApp.StartTime.ToUniversalTime().Ticks.ToString());
        Process? process = null;
        var cleanupStaging = false;
        try
        {
            process = Process.Start(start)
                ?? throw new InvalidOperationException("Generation updater supervisor could not be started.");
            progress.Report("IncludedUpdaterStarted", new { processId = process.Id });
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
            {
                progress.Complete(ready: false, ComponentUpdateOutcome.RecoveryRequired);
                return false;
            }
            var outcome = Path.Combine(settings.RoleDirectory, "supervised-update-result.json");
            if (!File.Exists(outcome))
            {
                progress.Complete(ready: false, ComponentUpdateOutcome.RecoveryRequired);
                return false;
            }
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outcome));
            var state = document.RootElement.GetProperty("state").GetString();
            cleanupStaging = state is "Committed" or "RolledBack";
            var terminal = state == "Committed" ? ComponentUpdateOutcome.Committed
                : state == "RolledBack" ? ComponentUpdateOutcome.RolledBack
                : ComponentUpdateOutcome.RecoveryRequired;
            progress.Complete(cleanupStaging, terminal);
            return cleanupStaging;
        }
        finally
        {
            // RecoveryRequired phải giữ prepared manifest/updater làm evidence và recovery source.
            if (cleanupStaging) CleanupSupervisorStagingIfExited(process, prepared.StagingDirectory);
            process?.Dispose();
        }
    }

    /// <summary>
    /// Start info cho supervisor: giữ console của updater hiển thị được tiến trình/lỗi —
    /// app GUI không có console sẵn nên child console-subsystem được cấp cửa sổ riêng khi
    /// không đặt CreateNoWindow; không redirect stdout/stderr vì launcher chỉ chờ exit,
    /// không đọc pipe (redirect không ai đọc có thể treo và nuốt lỗi vào void).
    /// </summary>
    internal static ProcessStartInfo CreateSupervisorStartInfo(string executablePath, string workingDirectory) => new()
    {
        FileName = executablePath,
        WorkingDirectory = workingDirectory,
        UseShellExecute = false,
    };

    private static string ReleasePublicKey()
    {
#if DEBUG
        return Environment.GetEnvironmentVariable("ROUTER_BALANCING_RELEASE_PUBLIC_KEY")
            is { Length: > 0 } overrideKey ? overrideKey : PackageSignatureVerifier.ReleasePublicKeyBase64;
#else
        return PackageSignatureVerifier.ReleasePublicKeyBase64;
#endif
    }

    internal static void CleanupSupervisorStagingIfExited(Process? process, string stagingDirectory)
    {
        bool exited;
        try { exited = process is null || process.HasExited; }
        catch (InvalidOperationException) { exited = false; }
        if (exited)
        {
            CleanupSupervisorStaging(stagingDirectory);
            return;
        }
        Console.Error.WriteLine("Supervisor staging retained because the updater has not exited.");
    }

    internal static void CleanupSupervisorStaging(string stagingDirectory)
    {
        try
        {
            if (Directory.Exists(stagingDirectory)) Directory.Delete(stagingDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Supervisor staging cleanup failed: {SensitiveDataRedactor.Redact(ex.Message)}");
        }
    }
}
