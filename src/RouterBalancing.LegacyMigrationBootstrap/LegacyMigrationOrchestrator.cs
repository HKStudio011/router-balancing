using System.Diagnostics;
using System.Text.Json;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Update;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Điều phối StableLaunch hoặc nested generation migration qua shipped updater.</summary>
public sealed class LegacyMigrationOrchestrator(
    string installRoot,
    string stateDirectory,
    IMigrationProcessRunner processRunner,
    MigrationOutcomeStore outcomeStore)
{
    private readonly string _installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
    private readonly string _stateDirectory = stateDirectory;
    private readonly UpdateProgressReporter _progress = new(
        Path.Combine(stateDirectory, "update-progress.jsonl"));

    /// <summary>Ưu tiên committed launch record; chỉ migrate khi chưa có generation committed.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_stateDirectory);
        var flatQuarantine = PreviousReleaseRecovery.ResolveQuarantineDirectory(
            _installRoot, "legacy-flat-payload-quarantine");
        var webviewQuarantine = PreviousReleaseRecovery.ResolveQuarantineDirectory(
            _installRoot, "legacy-flat-payload-quarantine-webview2");
        try
        {
            // v1.13.5 có thể để WebView2 quarantine trong state khi payload và AppData khác volume.
            PreviousReleaseRecovery.RestoreWebViewRuntime(_installRoot,
                Path.Combine(_stateDirectory, "legacy-flat-payload-quarantine-webview2"));
            PreviousReleaseRecovery.RestorePreviousFlatFiles(_installRoot, flatQuarantine);
            PreviousReleaseRecovery.RestoreWebViewRuntime(_installRoot, webviewQuarantine);
            await LegacyMigrationCleanup.RecoverPendingAsync(_installRoot, _stateDirectory, cancellationToken);
            var decision = StableLaunchResolver.Resolve(_installRoot, _stateDirectory);
            if (decision.Mode == StableLaunchMode.RecoveryRequired && decision.MissingGeneration)
            {
                // Generation đã mất hoàn toàn không còn gì để retry. Chỉ quarantine state sau khi
                // metadata của package mới hợp lệ, rồi cho phép migration thay vì kẹt RecoveryRequired.
                var metadataPath = Path.Combine(_installRoot, "LegacyMigration", "metadata.json");
                if (File.Exists(metadataPath))
                {
                    _ = LegacyMigrationMetadata.Parse(await File.ReadAllTextAsync(metadataPath, cancellationToken));
                    LegacyLaunchStateQuarantine.Quarantine(_stateDirectory);
                    return await MigrateAsync(cancellationToken);
                }
            }
            if (decision.Mode == StableLaunchMode.RecoveryRequired)
                return await WriteRecoveryAsync(decision.Error ?? "Committed launch record is invalid.", cancellationToken);
            if (decision.Mode == StableLaunchMode.StableLaunch)
            {
                var generation = Directory.GetParent(decision.AppExecutable!)?.Parent?.FullName;
                var quarantined = false;
                var webviewQuarantined = PreviousReleaseRecovery.QuarantineWebViewRuntime(
                    generation!, webviewQuarantine);
                if (PreviousReleaseRecovery.HasUnlistedFiles(generation!))
                {
                    using var previousHttp = new HttpClient();
                    if (Environment.GetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_BASE_URI") is { Length: > 0 } previousBase)
                        previousHttp.BaseAddress = new Uri(previousBase);
                    var recovery = new PreviousReleaseRecovery(previousHttp,
                        GenerationTrustedReleaseKey.PublicKeyBase64, () => Task.FromResult(true));
                    await recovery.QuarantinePreviousFlatFilesAsync("v1.12.4", generation!,
                        flatQuarantine, cancellationToken);
                    quarantined = true;
                }
                try
                {
                    var releaseId = ReadReleaseId(generation);
                    TraceStable("StableResolved");
                    TraceStable("AppStartRequested");
                    _progress.Report("StartupReadiness");
                    int appPid;
                    try
                    {
                        appPid = await processRunner.StartAppAndWaitAsync(CreateStartInfo(decision.AppExecutable!), cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // OCR T040: cancellation giữ OperationCanceledException, không coi là startup failure.
                        TraceStable($"AppStartFailed={SensitiveDataRedactor.Redact(ex.Message)}");
                        // Run này không sửa payload (không quarantine) → không phải candidate của update;
                        // giữ RecoveryRequired, không downgrade install đã commit (OCR T040 gate).
                        if (!quarantined && !webviewQuarantined) throw;
                        // Payload đã bị sửa trong run này → trở về previous stable (US3 scenario 2).
                        // Rollback không được chặn vì restore quarantine thất bại: log-and-continue
                        // (OCR T040 HIGH — destination WebView2 có thể bị App launch recreate).
                        if (webviewQuarantined)
                        {
                            try
                            {
                                PreviousReleaseRecovery.RestoreWebViewRuntime(generation!, webviewQuarantine);
                            }
                            catch (Exception restoreEx)
                            {
                                TraceStable($"WebViewRestoreFailed={SensitiveDataRedactor.Redact(restoreEx.Message)}");
                            }
                        }
                        if (quarantined)
                        {
                            try
                            {
                                PreviousReleaseRecovery.RestorePreviousFlatFiles(generation!, flatQuarantine);
                            }
                            catch (Exception restoreEx)
                            {
                                TraceStable($"FlatRestoreFailed={SensitiveDataRedactor.Redact(restoreEx.Message)}");
                            }
                        }
                        _ = await LegacyRestoreWatcher.LaunchAsync(_installRoot, _stateDirectory, releaseId,
                            processRunner, cancellationToken, downloadPreviousPackage: true);
                        return 1;
                    }
                    _progress.Report("StableLaunch", new { processId = appPid });
                    TraceStable($"AppStarted={appPid}");
                    await outcomeStore.WriteAsync(new MigrationOutcome
                    {
                        State = MigrationOutcomeState.Committed,
                        ReleaseId = releaseId,
                        GenerationDirectory = generation,
                        AppProcessId = appPid,
                        ProcessExitCode = 0,
                    }, cancellationToken);
                    TraceStable("OutcomePersisted");
                    _progress.Complete(ready: true, ComponentUpdateOutcome.Committed);
                    if (quarantined && Directory.Exists(flatQuarantine)) Directory.Delete(flatQuarantine, recursive: true);
                    if (webviewQuarantined && Directory.Exists(webviewQuarantine))
                        Directory.Delete(webviewQuarantine, recursive: true);
                    return 0;
                }
                catch
                {
                    if (webviewQuarantined) PreviousReleaseRecovery.RestoreWebViewRuntime(
                        generation!, webviewQuarantine);
                    if (quarantined) PreviousReleaseRecovery.RestorePreviousFlatFiles(generation!, flatQuarantine);
                    throw;
                }
            }

            return await MigrateAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            return await WriteRecoveryAsync(ex.Message, cancellationToken);
        }
    }

    private async Task<int> MigrateAsync(CancellationToken cancellationToken)
    {
        _progress.Report("MigrationGuard");
        LegacyMigrationMetadata? metadata = null;
        string? releaseId = null;
        var generation = string.Empty;
        var installRootMayHaveChanged = false;
        var webviewQuarantine = PreviousReleaseRecovery.ResolveQuarantineDirectory(
            _installRoot, "legacy-flat-payload-quarantine-webview2");
        var webviewQuarantined = false;
        try
        {
            webviewQuarantined = PreviousReleaseRecovery.QuarantineWebViewRuntime(
                _installRoot, webviewQuarantine);
            var metadataPath = Path.Combine(_installRoot, "LegacyMigration", "metadata.json");
            metadata = LegacyMigrationMetadata.Parse(await File.ReadAllTextAsync(metadataPath, cancellationToken));
            releaseId = metadata.ReleaseId;
            var package = GenerationBundleManifestLoader.SafePayloadPath(_installRoot, metadata.PackagePath);
            var signature = GenerationBundleManifestLoader.SafePayloadPath(_installRoot, metadata.SignaturePath);
            var generationsRoot = Path.Combine(_installRoot, "Generations");
            generation = GenerationBundleManifestLoader.SafePayloadPath(generationsRoot, releaseId);
            var updater = GenerationBundleManifestLoader.SafePayloadPath(_installRoot, "App/RouterBalancing.Updater.exe");
#if DEBUG
            var publicKey = Environment.GetEnvironmentVariable("ROUTER_BALANCING_RELEASE_PUBLIC_KEY")
                is { Length: > 0 } overrideKey ? overrideKey : GenerationTrustedReleaseKey.PublicKeyBase64;
#else
            var publicKey = GenerationTrustedReleaseKey.PublicKeyBase64;
#endif

            var stage = CreateStartInfo(updater);
            AddArguments(stage, "--generation", "--zip", package, "--signature", signature,
                "--public-key", publicKey, "--release-id", releaseId,
                "--staging-root", Path.Combine(generationsRoot, "staging"),
                "--generations-root", generationsRoot);
            await RunCheckedAsync(stage, cancellationToken);
            _progress.Report("Extraction");

            var migrate = CreateStartInfo(updater);
            _progress.Report("ComponentUpdate");
            var port = Environment.GetEnvironmentVariable("ROUTER_BALANCING_LEGACY_MIGRATION_PORT")
                is { Length: > 0 } overridePort ? overridePort : "5280";
            AddArguments(migrate, "--migrate-legacy", "--legacy-dir", _installRoot,
                "--generation-dir", generation, "--package", package, "--signature", signature,
                "--public-key", publicKey, "--release-id", releaseId, "--port", port,
                "--owner-exe", GenerationBundleManifestLoader.SafePayloadPath(
                    generation, "Owner/RouterBalancing.SocketOwner.exe"),
                "--state-directory", _stateDirectory, "--defer-legacy-restore");
            installRootMayHaveChanged = true;
            await RunCheckedAsync(migrate, cancellationToken);
            _progress.Report("Drain");
        }
        catch (Exception ex) when (ex is not LegacyOwnerCleanupFailedException)
        {
            if (webviewQuarantined) PreviousReleaseRecovery.RestoreWebViewRuntime(
                _installRoot, webviewQuarantine);
            await TryWritePrefailureAsync(releaseId, ex, cancellationToken);
            // Stage vẫn dùng shipped backup; chỉ migration đã bắt đầu mới tải previous package.
            await LegacyRestoreWatcher.LaunchAsync(_installRoot, _stateDirectory,
                releaseId, processRunner, cancellationToken,
                downloadPreviousPackage: installRootMayHaveChanged);
            return 1;
        }

        try
        {
            var app = GenerationBundleManifestLoader.SafePayloadPath(generation, "App/router-balancing.exe");
            await TryAppendAppLaunchLogAsync($"Starting={app}\n", cancellationToken);
            _ = await processRunner.StartAppAndWaitAsync(CreateStartInfo(app), cancellationToken);
            _progress.Report("Readiness");
        }
        catch (Exception ex)
        {
            if (webviewQuarantined) PreviousReleaseRecovery.RestoreWebViewRuntime(
                _installRoot, webviewQuarantine);
            await TryAppendAppLaunchLogAsync($"Error={ex.Message}\n", CancellationToken.None);
            // Startup sau commit cũng phải trở về previous stable; watcher dừng exact candidate processes.
            await LegacyRestoreWatcher.LaunchAsync(_installRoot, _stateDirectory,
                metadata!.ReleaseId, processRunner, cancellationToken,
                downloadPreviousPackage: true);
            return 1;
        }

        _progress.Report("GuardCleanup");
        var flatQuarantine = PreviousReleaseRecovery.ResolveQuarantineDirectory(
            _installRoot, "legacy-flat-payload-quarantine");
        var residueEvacuated = false;
        try
        {
            residueEvacuated = LegacyMigrationCleanup.EvacuateLegacyResidue(_installRoot, flatQuarantine);
        }
        catch (Exception ex)
        {
            // Cùng semantics với cleanup failure: không launch restore; pre-failure log giữ hiện trường.
            await TryWritePrefailureAsync(releaseId, ex, cancellationToken);
            return await WriteRecoveryAsync(ex.Message, cancellationToken,
                metadata!.ReleaseId, generation);
        }
        var cleanup = new LegacyMigrationCleanup(_installRoot, _stateDirectory, processRunner);
        var outcomeCommitted = false;
        LegacyMigrationCleanupResult? result = null;
        try
        {
            result = await cleanup.CompleteAsync(metadata!.ReleaseId, cancellationToken);
            _progress.Report("StartupReadiness", new { processId = result.AppProcessId });
            await outcomeStore.WriteAsync(new MigrationOutcome
            {
                State = MigrationOutcomeState.Committed,
                ReleaseId = result.ReleaseId,
                GenerationDirectory = _installRoot,
                AppProcessId = result.AppProcessId,
                ProcessExitCode = 0,
            }, cancellationToken);
            outcomeCommitted = true;
            _progress.Complete(ready: true, ComponentUpdateOutcome.Committed);
            cleanup.MarkReadyToDelete();
            await cleanup.CommitAsync();
            if (residueEvacuated && Directory.Exists(flatQuarantine))
                Directory.Delete(flatQuarantine, recursive: true);
            if (webviewQuarantined && Directory.Exists(webviewQuarantine))
                Directory.Delete(webviewQuarantine, recursive: true);
            return 0;
        }
        catch (Exception ex)
        {
            if (!outcomeCommitted)
            {
                try { await cleanup.RollbackAsync(); }
                catch (Exception rollbackError)
                {
                    ex = new AggregateException(ex, rollbackError);
                }
                // Trả residue legacy về đúng chỗ khi commit chưa hoàn tất; sau commit thì
                // quarantine sẽ được startup sau dọn tiếp nên không restore lại vào root.
                if (residueEvacuated)
                {
                    try { PreviousReleaseRecovery.RestorePreviousFlatFiles(_installRoot, flatQuarantine); }
                    catch (Exception restoreError)
                    {
                        ex = new AggregateException(ex, restoreError);
                    }
                }
            }
            if (webviewQuarantined) PreviousReleaseRecovery.RestoreWebViewRuntime(
                _installRoot, webviewQuarantine);
            return outcomeCommitted && result is not null
                ? await WriteRecoveryAsync(ex.Message, cancellationToken,
                    result.ReleaseId, _installRoot, result.AppProcessId)
                : await WriteRecoveryAsync(ex.Message, cancellationToken,
                    metadata!.ReleaseId, generation);
        }
    }

    private async Task TryAppendAppLaunchLogAsync(string message, CancellationToken cancellationToken)
    {
        try
        {
            await File.AppendAllTextAsync(Path.Combine(_stateDirectory, "legacy-app-launch.log"),
                SensitiveDataRedactor.Redact(message), cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Diagnostic không được chặn startup recovery hoặc quyền sở hữu candidate processes.
            Console.Error.WriteLine($"Cannot write App launch log: {SensitiveDataRedactor.Redact(ex.Message)}");
        }
    }

    private async Task TryWritePrefailureAsync(string? releaseId, Exception exception, CancellationToken cancellationToken)
    {
        try
        {
            await File.WriteAllTextAsync(Path.Combine(_stateDirectory, "legacy-bootstrap-prefailure.log"),
                $"ReleaseId={releaseId ?? "unknown"}\nError={SensitiveDataRedactor.Redact(exception.Message)}", cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Diagnostics không được chặn restore watcher sau metadata/path failure.
            Console.Error.WriteLine($"Cannot write migration pre-failure log: {SensitiveDataRedactor.Redact(ex.Message)}");
        }
    }

    private async Task RunCheckedAsync(ProcessStartInfo start, CancellationToken cancellationToken)
    {
        var exit = await processRunner.RunAsync(start, cancellationToken);
        if (exit == 2) throw new LegacyOwnerCleanupFailedException("Owner/candidate cleanup was not confirmed.");
        if (exit != 0) throw new InvalidOperationException($"Migration process failed with exit code {exit}.");
    }

    private static string ReadReleaseId(string? generation)
    {
        if (generation is null) throw new InvalidDataException("Stable generation identity is missing.");
        var bundle = Path.Combine(generation, "bundle.json");
        if (!File.Exists(bundle)) throw new InvalidDataException("Stable bundle identity is missing.");
        using var document = JsonDocument.Parse(File.ReadAllText(bundle));
        var releaseId = document.RootElement.TryGetProperty("releaseId", out var camel)
            ? camel.GetString()
            : document.RootElement.GetProperty("ReleaseId").GetString();
        if (string.IsNullOrWhiteSpace(releaseId)) throw new InvalidDataException("Stable bundle identity is missing.");
        return releaseId;
    }

    private ProcessStartInfo CreateStartInfo(string fileName)
    {
        var start = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = Path.GetDirectoryName(fileName)!,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] =
            Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY") is { Length: > 0 } persistent
                ? persistent : _stateDirectory;
        start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = _stateDirectory;
        start.Environment["WEBVIEW2_USER_DATA_FOLDER"] = Path.Combine(_stateDirectory, "webview2");
        return start;
    }

    private static void AddArguments(ProcessStartInfo start, params string[] arguments)
    {
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
    }

    private void TraceStable(string stage)
    {
        try
        {
            Directory.CreateDirectory(_stateDirectory);
            File.AppendAllText(Path.Combine(_stateDirectory, "legacy-stable-trace.log"),
                $"{DateTime.UtcNow:O} {stage}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Trace không được thay đổi stable-launch outcome.
        }
    }

    /// <summary>Persist RecoveryRequired/fallback cho pending hoặc post-commit failure.</summary>
    public async Task<int> WriteRecoveryAsync(string error, CancellationToken cancellationToken,
        string? releaseId = null, string? generationDirectory = null, int? appProcessId = null)
    {
        error = SensitiveDataRedactor.Redact(error) ?? "Unknown recovery failure.";
        _progress.Complete(ready: false, ComponentUpdateOutcome.RecoveryRequired);
        try
        {
            await outcomeStore.WriteAsync(new MigrationOutcome
            {
                State = MigrationOutcomeState.RecoveryRequired,
                ReleaseId = releaseId,
                GenerationDirectory = generationDirectory,
                AppProcessId = appProcessId,
                Error = error,
                ProcessExitCode = 1,
            }, cancellationToken);
        }
        catch (Exception storeException)
        {
            Directory.CreateDirectory(_stateDirectory);
            var fallback = $"RecoveryRequired\nReleaseId={releaseId}\nGenerationDirectory={generationDirectory}\n" +
                $"Error={error}\nOutcomePersistenceError={SensitiveDataRedactor.Redact(storeException.Message)}";
            await File.WriteAllTextAsync(Path.Combine(_stateDirectory, "legacy-bootstrap-recovery.log"),
                fallback, CancellationToken.None);
        }
        return 1;
    }
}
