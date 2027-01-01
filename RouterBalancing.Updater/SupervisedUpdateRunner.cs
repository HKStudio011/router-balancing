using System.Diagnostics;
using System.Runtime.Versioning;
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
[SupportedOSPlatform("windows")]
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
        OwnerOutputBuffer? output = null;
        var outcome = ComponentUpdateOutcome.RecoveryRequired;
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = prepared.ExecutablePath,
                WorkingDirectory = prepared.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            var componentMode = File.Exists(Path.Combine(prepared.StagingDirectory, "component-manifest.json"));
            AddArguments(start, componentMode ? "--component" : "--generation", "--zip", zip, "--signature", signature,
                "--public-key", publicKey, "--release-id", releaseId,
                "--staging-root", stagingRoot, "--generations-root", generationsRoot,
                "--owner-role-directory", roleDirectory);
            if (componentMode)
            {
                AddArguments(start, "--prepared-root", prepared.StagingDirectory,
                    "--current-payload-root", currentPayloadRoot,
                    "--old-app-pid", oldAppPid,
                    "--old-app-started-utc-ticks", oldAppStartedUtcTicks);
                foreach (var name in new[] { "--public-port", "--data-directory", "--runtime-directory", "--lan-access" })
                {
                    if (values.TryGetValue(name, out var value)) AddArguments(start, name, value);
                }
            }
            process = Process.Start(start) ?? throw new InvalidOperationException("Included updater could not be started.");
            output = new OwnerOutputBuffer(process);
            var includedStartedUtc = DateTime.UtcNow;
            progress.Report("IncludedUpdaterStarted", new { processId = process.Id });
            try
            {
                await WaitForIncludedExitAsync(process, TimeSpan.FromMinutes(2));
            }
            catch (TimeoutException) when (!ShouldGrantRollbackGrace(progress, includedStartedUtc))
            {
                // Không có tín hiệu Rollback — coi như treo thật sự; giữ output của updater làm bằng chứng.
                Console.Error.WriteLine(SensitiveDataRedactor.Redact(
                    $"Included updater deadline exceeded: {output.Snapshot()}"));
                throw;
            }
            catch (TimeoutException)
            {
                // Updater đang rollback hợp lệ: restore restart old App và chờ readiness tới 60s nữa,
                // deadline cố định 2 phút sẽ giết nó giữa restore và mất terminal result — cấp thêm cửa sổ.
                await WaitForIncludedExitAsync(process, TimeSpan.FromMinutes(3));
            }
            if (process.ExitCode != 0) Console.Error.WriteLine(SensitiveDataRedactor.Redact(
                $"Included updater failed: {output.Snapshot()}"));
            if (process.ExitCode == 0 && componentMode)
            {
                var resultPath = Path.Combine(roleDirectory, "component-update-result.json");
                if (!File.Exists(resultPath)) throw new InvalidDataException("Component update outcome is missing.");
                using var document = JsonDocument.Parse(File.ReadAllText(resultPath));
                outcome = document.RootElement.GetProperty("state").GetString() switch
                {
                    "Committed" => ComponentUpdateOutcome.Committed,
                    "RolledBack" => ComponentUpdateOutcome.RolledBack,
                    _ => throw new InvalidDataException("Component update did not prove a successful terminal outcome."),
                };
                WriteOutcome(roleDirectory, progress, outcome, currentPayloadRoot);
                Console.Error.WriteLine($"Supervisor: component outcome {outcome} written at {DateTime.UtcNow:O}.");
                return 0;
            }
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
            if (IsNoMutationFailure(process.ExitCode, componentMode))
            {
                // Included updater fail trước mọi mutation (validate/prepare/preflight): không có
                // gì để rollback — giữ App/Owner/Keeper sống (app đang chạy bình thường với
                // payload cũ); outcome "Failed" phân biệt với crash thật sự cần recovery.
                // Lỗi của child đã in qua output snapshot phía trên.
                Console.Error.WriteLine(
                    "Supervisor: component update failed before any mutation; "
                    + "components were left running and no rollback was attempted.");
                outcome = ComponentUpdateOutcome.RecoveryRequired; // giữ staging làm evidence (finally)
                WriteOutcome(roleDirectory, progress, ComponentUpdateOutcome.RecoveryRequired,
                    currentPayloadRoot, state: "Failed");
                return 1;
            }
            var recoveryExit = await RecoverAfterCrashAsync(process, previousReleaseId, currentPayloadRoot, prepared,
                publicKey, roleDirectory, progress);
            outcome = recoveryExit == 0 ? ComponentUpdateOutcome.RolledBack : ComponentUpdateOutcome.RecoveryRequired;
            return recoveryExit;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Supervisor stage failed: {SensitiveDataRedactor.Redact(ex.ToString())}");
            if (output is not null)
                Console.Error.WriteLine($"Included updater output: {SensitiveDataRedactor.Redact(output.Snapshot())}");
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

    /// <summary>
    /// Included component updater đã báo failure trước mọi mutation (exit
    /// <see cref="ComponentUpdateRunner.NoMutationFailureExitCode"/>): không có gì để
    /// rollback nên supervisor phải giữ App/Owner/Keeper sống thay vì giết process +
    /// ghi RecoveryRequired như crash thật sự sau commit.
    /// </summary>
    internal static bool IsNoMutationFailure(int exitCode, bool componentMode) =>
        componentMode && exitCode == ComponentUpdateRunner.NoMutationFailureExitCode;

    private static async Task<int> RecoverAfterCrashAsync(Process? process, string previousReleaseId,
        string currentPayloadRoot, PreparedPackageUpdater prepared, string publicKey, string roleDirectory,
        UpdateProgressReporter progress)
    {
        progress.Report("Rollback");
        if (process is null || !await EnsureExitedAsync(process)) return 1;
        var failedManifest = JsonSerializer.Deserialize<ComponentUpdateManifest>(
            File.ReadAllText(Path.Combine(prepared.StagingDirectory, "component-manifest.json")), ManifestJsonOptions)
            ?? throw new InvalidDataException("Failed component manifest is missing.");
        var changedKinds = failedManifest.Components.Where(component => component.Changed)
            .Select(component => component.Kind).Distinct().ToArray();
        var appExecutable = Path.Combine(currentPayloadRoot, "App", "router-balancing.exe");
        var processPaths = new List<string>();
        if (changedKinds.Length > 0) processPaths.Add(appExecutable);
        if (changedKinds.Length > 1 || (changedKinds.Length == 1 && changedKinds[0] != ComponentKind.App))
        {
            // Cleanup chạy trước mọi terminal return, kể cả combined hoặc release-ID không đổi.
            processPaths.Add(Path.Combine(currentPayloadRoot, "Owner", "RouterBalancing.SocketOwner.exe"));
            processPaths.Add(Path.Combine(currentPayloadRoot, "Keeper", "RouterBalancing.Keeper.exe"));
        }
        var supervisorStagingRoot = Directory.GetParent(prepared.StagingDirectory)?.FullName;
        if (supervisorStagingRoot is not null && Directory.Exists(supervisorStagingRoot))
        {
            processPaths.AddRange(Directory.EnumerateFiles(supervisorStagingRoot,
                "RouterBalancing.Keeper.exe", SearchOption.AllDirectories));
        }
        await StopExactProcessesAsync(processPaths);
        if (changedKinds.Length != 1 || string.Equals(
                ReadReleaseId(currentPayloadRoot), previousReleaseId, StringComparison.OrdinalIgnoreCase))
        {
            WriteOutcome(roleDirectory, progress, ComponentUpdateOutcome.RecoveryRequired, currentPayloadRoot);
            return 1;
        }

        var changedComponent = changedKinds[0];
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
            CreateNoWindow = true,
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

    private static async Task StopExactProcessesAsync(IReadOnlyCollection<string> executables)
    {
        if (executables.Count == 0) return;
        var expected = executables.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matches = new List<(Process Process, ComponentProcessIdentity Identity)>();
        try
        {
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    var executable = process.MainModule?.FileName;
                    if (executable is null || !expected.Contains(executable))
                    {
                        process.Dispose();
                        continue;
                    }
                    matches.Add((process, new ComponentProcessIdentity(process.Id,
                        process.StartTime.ToUniversalTime().Ticks, executable)));
                }
                catch
                {
                    process.Dispose();
                }
            }
            if (matches.GroupBy(match => match.Identity.ExecutablePath, StringComparer.OrdinalIgnoreCase)
                .Any(group => group.Count() > 1))
            {
                throw new InvalidOperationException("Multiple component processes match a payload path.");
            }
            // Mọi identity được preflight trước khi process đầu tiên bị dừng; StopAsync verify lại PID+start-time+path.
            foreach (var match in matches)
                await ComponentUpdateProcess.StopAsync(match.Identity, CancellationToken.None);
        }
        finally
        {
            foreach (var match in matches) match.Process.Dispose();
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

    internal static async Task WaitForIncludedExitAsync(Process process, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        try
        {
            while (!process.HasExited) await Task.Delay(50, deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Included updater did not exit before the supervisor deadline.");
        }
    }

    /// <summary>
    /// Journal có phase Rollback sau khi updater hiện tại bắt đầu: đường restore cần thêm thời
    /// gian hợp lệ ngoài deadline cố định (restart old App + chờ readiness tới 60s), nên supervisor
    /// cấp thêm cửa sổ thay vì kill giữa restore. Rollback cũ của update trước trong cùng data
    /// directory không được tính (lọc theo timestamp).
    /// </summary>
    internal static bool ShouldGrantRollbackGrace(UpdateProgressReporter progress, DateTime startedUtc)
    {
        var started = new DateTimeOffset(startedUtc, TimeSpan.Zero);
        return progress.Events.Any(entry => entry.Phase == "Rollback" && entry.At > started);
    }

    internal static async Task WaitForCommitAsync(string roleDirectory)
    {
        var bootstrap = new OwnerRoleBootstrap(roleDirectory);
        using var owner = new OwnerControlGrpcClient(await bootstrap.ReadCurrentAsync(OwnerRole.Updater));
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (DateTime.UtcNow < deadline)
        {
            // Một call gRPC không deadline có thể treo vĩnh viễn (channel tự reconnect kể cả khi
            // server đã chết) — giới hạn mỗi poll 10s; deadline 2 phút vẫn govern toàn bộ lần chờ.
            var snapshot = await owner.GetHandoffAsync().WaitAsync(TimeSpan.FromSeconds(10));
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
            CreateNoWindow = true,
            ArgumentList = { "-NoProfile", "-Command", command },
        });
    }

    private static void WriteOutcome(string roleDirectory, UpdateProgressReporter progress,
        ComponentUpdateOutcome outcome, string finalDirectory, string? state = null)
    {
        progress.Complete(outcome is ComponentUpdateOutcome.Committed or ComponentUpdateOutcome.RolledBack, outcome);
        Directory.CreateDirectory(roleDirectory);
        var path = Path.Combine(roleDirectory, "supervised-update-result.json");
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new { state = state ?? outcome.ToString(), finalDirectory }));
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

    internal static void CleanupSupervisorStagingIfExited(Process? process, string stagingDirectory)
    {
        try
        {
            if (process is not null && !process.HasExited) return;
            var stagingRoot = Directory.GetParent(stagingDirectory)?.FullName;
            if (stagingRoot is null || !Directory.Exists(stagingRoot)) return;
            foreach (var package in Directory.GetDirectories(stagingRoot, "package-*"))
            {
                if (HasRunningProcessesUnder(package))
                {
                    Console.Error.WriteLine($"Supervisor staging cleanup: retained {Path.GetFileName(package)} (process running) at {DateTime.UtcNow:O}.");
                    continue;
                }
                Console.Error.WriteLine($"Supervisor staging cleanup: deleting {Path.GetFileName(package)} at {DateTime.UtcNow:O}.");
                Directory.Delete(package, recursive: true);
                Console.Error.WriteLine($"Supervisor staging cleanup: deleted {Path.GetFileName(package)} at {DateTime.UtcNow:O}.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Supervisor staging cleanup failed: {SensitiveDataRedactor.Redact(ex.Message)}");
        }
    }

    private static bool HasRunningProcessesUnder(string directory)
    {
        var prefix = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.MainModule?.FileName?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
                    return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Process vừa exit không chặn cleanup package đã xác định.
            }
            finally
            {
                process.Dispose();
            }
        }
        return false;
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
