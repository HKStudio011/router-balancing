using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Readiness;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Update;
using RouterBalancing.SocketOwner.ControlPlane;
using RouterBalancing.SocketOwner.Generations;

namespace RouterBalancing.Updater;

/// <summary>Supervisor độc lập với App, chạy included updater và sở hữu normal/crash outcomes.</summary>
internal static class SupervisedUpdateRunner
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
    };

    internal static async Task<int> RunAsync(string[] args)
    {
        var values = ParseArguments(args);
        string Required(string name) => values.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value)
            ? value : throw new ArgumentException($"Missing {name} argument.");
        var zip = Required("--zip");
        var signature = Required("--signature");
        var releaseId = Required("--release-id");
        var stagingRoot = Required("--staging-root");
        var generationsRoot = Required("--generations-root");
        var roleDirectory = Required("--owner-role-directory");
        var currentPayloadRoot = Required("--current-payload-root");
        var oldAppPid = values.GetValueOrDefault("--old-app-pid") ?? "0";
        var oldAppStartedUtcTicks = values.GetValueOrDefault("--old-app-started-utc-ticks") ?? "0";
        var publicKey = values.GetValueOrDefault("--public-key") ?? PackageSignatureVerifier.ReleasePublicKeyBase64;
        var progress = UpdateProgressReporter.ForRoleDirectory(roleDirectory);
        progress.Report("Verification");
        var prepared = PackageUpdateSupervisor.Prepare(zip, signature, releaseId, stagingRoot, publicKey);
        progress.Report("Extraction");
        var previousReleaseId = ReadReleaseId(currentPayloadRoot);
        Process? process = null;
        var outcome = ComponentUpdateOutcome.RecoveryRequired;
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = prepared.ExecutablePath,
                WorkingDirectory = prepared.WorkingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            AddArguments(start, "--generation", "--zip", zip, "--signature", signature,
                "--public-key", publicKey, "--release-id", releaseId,
                "--staging-root", stagingRoot, "--generations-root", generationsRoot,
                "--owner-role-directory", roleDirectory);
            process = Process.Start(start) ?? throw new InvalidOperationException("Included updater could not be started.");
            progress.Report("IncludedUpdaterStarted", new { processId = process.Id });
            var standardOutput = process.StandardOutput.ReadToEndAsync();
            var standardError = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
            if (process.ExitCode != 0) Console.Error.WriteLine(SensitiveDataRedactor.Redact(
                $"Included updater failed: {await standardError}{await standardOutput}"));
            if (process.ExitCode == 0)
            {
                progress.Report("Drain");
                await WaitForCommitAsync(roleDirectory);
                progress.Report("StartupReadiness");
                StartApplicationAfterCurrentExit(Path.Combine(generationsRoot, releaseId),
                    oldAppPid, oldAppStartedUtcTicks);
                outcome = ComponentUpdateOutcome.Committed;
                WriteOutcome(roleDirectory, progress, outcome, Path.Combine(generationsRoot, releaseId));
                return 0;
            }
            var recoveryExit = await RecoverAfterCrashAsync(process, previousReleaseId, currentPayloadRoot, prepared,
                publicKey, roleDirectory, progress);
            outcome = recoveryExit == 0 ? ComponentUpdateOutcome.RolledBack : ComponentUpdateOutcome.RecoveryRequired;
            return recoveryExit;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Supervisor stage failed: {SensitiveDataRedactor.Redact(ex.ToString())}");
            var recoveryExit = await RecoverAfterCrashAsync(process, previousReleaseId, currentPayloadRoot, prepared,
                publicKey, roleDirectory, progress);
            outcome = recoveryExit == 0 ? ComponentUpdateOutcome.RolledBack : ComponentUpdateOutcome.RecoveryRequired;
            return recoveryExit;
        }
        finally
        {
            if (outcome != ComponentUpdateOutcome.RecoveryRequired)
                CleanupSupervisorStagingIfExited(process, prepared.StagingDirectory);
            process?.Dispose();
        }
    }

    private static async Task<int> RecoverAfterCrashAsync(Process? process, string previousReleaseId,
        string currentPayloadRoot, PreparedPackageUpdater prepared, string publicKey, string roleDirectory,
        UpdateProgressReporter progress)
    {
        progress.Report("Rollback");
        if (process is null || !await EnsureExitedAsync(process)) return 1;
        if (string.Equals(ReadReleaseId(currentPayloadRoot), previousReleaseId, StringComparison.OrdinalIgnoreCase))
        {
            WriteOutcome(roleDirectory, progress, ComponentUpdateOutcome.RecoveryRequired, currentPayloadRoot);
            return 1;
        }
        var failedManifest = JsonSerializer.Deserialize<ComponentUpdateManifest>(
            File.ReadAllText(Path.Combine(prepared.StagingDirectory, "component-manifest.json")), ManifestJsonOptions)
            ?? throw new InvalidDataException("Failed component manifest is missing.");
        var changedKinds = failedManifest.Components.Where(component => component.Changed)
            .Select(component => component.Kind).Distinct().ToArray();
        if (changedKinds.Length != 1)
        {
            WriteOutcome(roleDirectory, progress, ComponentUpdateOutcome.RecoveryRequired, currentPayloadRoot);
            return 1;
        }

        var changedComponent = changedKinds[0];
        var appExecutable = Path.Combine(currentPayloadRoot, "App", "router-balancing.exe");
        await StopExactProcessAsync(appExecutable);
        if (changedComponent != ComponentKind.App)
        {
            // Backend recovery cần normal App start để attach/start lại đúng previous runtime.
            await StopExactProcessAsync(Path.Combine(currentPayloadRoot,
                "Owner", "RouterBalancing.SocketOwner.exe"));
            await StopExactProcessAsync(Path.Combine(currentPayloadRoot,
                "Keeper", "RouterBalancing.Keeper.exe"));
        }
        var previousTag = "v" + previousReleaseId;
        using var previousHttp = new HttpClient();
        if (Environment.GetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_BASE_URI") is { Length: > 0 } previousBase)
            previousHttp.BaseAddress = new Uri(previousBase);
#if DEBUG
        var previousPublicKey = Environment.GetEnvironmentVariable("ROUTER_BALANCING_PREVIOUS_PUBLIC_KEY")
            is { Length: > 0 } overrideKey ? overrideKey : GenerationTrustedReleaseKey.PublicKeyBase64;
#else
        var previousPublicKey = GenerationTrustedReleaseKey.PublicKeyBase64;
#endif
        var recovery = new PreviousReleaseRecovery(previousHttp, previousPublicKey,
            () => StartPreviousAppAsync(appExecutable, previousReleaseId));
        var outcome = await recovery.RestoreAsync(previousTag, changedComponent, currentPayloadRoot, failedManifest);
        if (outcome == ComponentUpdateOutcome.RolledBack)
        {
            GenerationPackageInspector.ValidateCurrentPayload(currentPayloadRoot);
            WriteOutcome(roleDirectory, progress, ComponentUpdateOutcome.RolledBack, currentPayloadRoot);
            return 0;
        }
        WriteOutcome(roleDirectory, progress, ComponentUpdateOutcome.RecoveryRequired, currentPayloadRoot);
        return 1;
    }

    private static async Task<bool> StartPreviousAppAsync(string appExecutable, string previousReleaseId)
    {
        var start = new ProcessStartInfo
        {
            FileName = appExecutable,
            WorkingDirectory = Path.GetDirectoryName(appExecutable)!,
            UseShellExecute = false,
        };
        var readiness = AppReadinessLaunch.Create();
        AppReadinessPipe.ConfigureForProcessStart(start, readiness);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Previous application could not be started.");
        try
        {
            if (previousReleaseId == "1.12.4")
                await LegacyProcessReadiness.WaitAsync(process, TimeSpan.FromSeconds(60), CancellationToken.None);
            else
                await AppReadinessPipe.WaitForAcknowledgementAsync(
                    readiness, process, TimeSpan.FromSeconds(60), CancellationToken.None);
            return true;
        }
        catch
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            throw;
        }
    }

    private static async Task StopExactProcessAsync(string executable)
    {
        var matches = new List<Process>();
        try
        {
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
                        matches.Add(process);
                    else
                        process.Dispose();
                }
                catch
                {
                    process.Dispose();
                }
            }
            if (matches.Count > 1) throw new InvalidOperationException("Multiple component processes match the payload path.");
            if (matches.Count == 0) return;
            var componentProcess = matches[0];
            var identity = new ComponentProcessIdentity(componentProcess.Id,
                componentProcess.StartTime.ToUniversalTime().Ticks, executable);
            await ComponentUpdateProcess.StopAsync(identity, CancellationToken.None);
        }
        finally
        {
            foreach (var process in matches) process.Dispose();
        }
    }

    private static async Task<bool> EnsureExitedAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            return process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static async Task WaitForCommitAsync(string roleDirectory)
    {
        var bootstrap = new OwnerRoleBootstrap(roleDirectory);
        using var owner = new OwnerControlGrpcClient(await bootstrap.ReadCurrentAsync(OwnerRole.Updater));
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (DateTime.UtcNow < deadline)
        {
            var snapshot = await owner.GetHandoffAsync();
            if (snapshot.State == "Committed") return;
            if (snapshot.State is "Aborted" or "Faulted" or "RecoveryRequired")
                throw new InvalidOperationException($"Handoff failed: {SensitiveDataRedactor.Redact(JsonSerializer.Serialize(snapshot))}");
            await Task.Delay(100);
        }
        throw new TimeoutException("Handoff did not commit before the deadline.");
    }

    private static void StartApplicationAfterCurrentExit(string generationDirectory,
        string oldAppPid, string oldAppStartedUtcTicks)
    {
        var appDirectory = Path.Combine(generationDirectory, "App");
        var executable = Path.Combine(appDirectory, "router-balancing.exe");
        var waitForOldApp = oldAppPid == "0" ? string.Empty :
            $"while ($oldApp = Get-Process -Id {oldAppPid} -ErrorAction SilentlyContinue) " +
            $"{{ if ($oldApp.StartTime.ToUniversalTime().Ticks -ne {oldAppStartedUtcTicks}) {{ break }}; Start-Sleep -Milliseconds 200 }}; ";
        var command = waitForOldApp + $"Start-Process -FilePath '{executable.Replace("'", "''")}' " +
            $"-WorkingDirectory '{appDirectory.Replace("'", "''")}'";
        _ = Process.Start(new ProcessStartInfo
        {
            FileName = "pwsh",
            UseShellExecute = false,
            ArgumentList = { "-NoProfile", "-Command", command },
        });
    }

    private static void WriteOutcome(string roleDirectory, UpdateProgressReporter progress,
        ComponentUpdateOutcome outcome, string finalDirectory)
    {
        progress.Complete(outcome is ComponentUpdateOutcome.Committed or ComponentUpdateOutcome.RolledBack, outcome);
        Directory.CreateDirectory(roleDirectory);
        var path = Path.Combine(roleDirectory, "supervised-update-result.json");
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new { state = outcome.ToString(), finalDirectory }));
        File.Move(temporary, path, overwrite: true);
    }

    private static string ReadReleaseId(string root)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "bundle.json")));
        return (document.RootElement.TryGetProperty("releaseId", out var camel)
                ? camel.GetString()
                : document.RootElement.GetProperty("ReleaseId").GetString())
            ?? throw new InvalidDataException("Current bundle has no release identity.");
    }

    private static void CleanupSupervisorStagingIfExited(Process? process, string stagingDirectory)
    {
        try
        {
            if (process is null || process.HasExited)
            {
                if (Directory.Exists(stagingDirectory)) Directory.Delete(stagingDirectory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Supervisor staging cleanup failed: {SensitiveDataRedactor.Redact(ex.Message)}");
        }
    }

    private static Dictionary<string, string> ParseArguments(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 1; index < args.Length; index += 2)
        {
            if (index + 1 >= args.Length) throw new ArgumentException("Supervisor arguments must be name/value pairs.");
            values[args[index]] = args[index + 1];
        }
        return values;
    }

    private static void AddArguments(ProcessStartInfo start, params string[] arguments)
    {
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
    }
}
