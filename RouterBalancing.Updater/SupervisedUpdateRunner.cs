using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using Grpc.Core;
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

    // Gap im lặng hợp lệ dài nhất quan sát được ~40s (e2e), worst-case ước tính ~100s tại
    // CreateOwnerStep; trong-block dài nhất là Owner-side handoff 2 phút. 3 phút là margin >=3x.
    private static readonly TimeSpan IncludedUpdaterIdleTimeout = TimeSpan.FromMinutes(3);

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
                await WaitForIncludedExitAsync(process, progress, includedStartedUtc, IncludedUpdaterIdleTimeout);
            }
            catch (TimeoutException)
            {
                // Idle timeout là treo thật sự; giữ output của updater làm bằng chứng đã redact.
                Console.Error.WriteLine(SensitiveDataRedactor.Redact(
                    $"Included updater deadline exceeded: {output?.Snapshot() ?? "Output unavailable"}"));
                throw;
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
                await WaitForCommitAsync(roleDirectory, progress);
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
            // Combined (hoặc release-id không đổi) không restore được về một release duy nhất,
            // nhưng StopExactProcessesAsync phía trên đã giết App/Owner/Keeper — production
            // 2/1/2027 user bị bỏ với app chết sau RecoveryRequired. Tự khởi động lại app hiện
            // tại (payload giữ nguyên, readiness retry 1 lần) trước khi tuyên bố thất bại;
            // outcome vẫn RecoveryRequired vì update đã fail và payload integrity chưa được
            // chứng minh — user phải tự xác nhận payload trước khi tin.
            var restarted = false;
            try
            {
                restarted = await StartAppWithReadinessRetryAsync(
                    () => StartPreviousAppAsync(appExecutable, previousReleaseId));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Supervisor: app restart after recovery failed both attempts; "
                    + "user must start the app manually. " + SensitiveDataRedactor.Redact(ex.Message));
            }
            progress.Report("RestartAfterRecovery", new { restarted });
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
            () => StartAppWithReadinessRetryAsync(() => StartPreviousAppAsync(appExecutable, previousReleaseId)));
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

    /// <summary>
    /// Khởi động app với đúng một lần thử lại: readiness flake 60s (known trên VM load cao —
    /// production 2/1/2027: attempt restart duy nhất fail, user phải manual restart và lần
    /// manual đó cũng trượt readiness) không được kết luận sau attempt đầu. Process của attempt
    /// fail đã bị kill trong chính attempt đó nên attempt sau sạch hoàn toàn (fresh readiness wait).
    /// </summary>
    /// <param name="startAttempt">Hành động khởi động app một lần; ném khi readiness không ACK.</param>
    /// <returns><see langword="true"/> khi attempt đầu hoặc attempt thử lại ACK readiness.</returns>
    /// <exception cref="Exception">Lỗi từ attempt thứ hai — caller quyết định outcome recovery.</exception>
    internal static async Task<bool> StartAppWithReadinessRetryAsync(Func<Task<bool>> startAttempt)
    {
        try
        {
            return await startAttempt();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Supervisor: app start attempt 1 failed: "
                + SensitiveDataRedactor.Redact(ex.Message) + "; retrying once.");
            return await startAttempt();
        }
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

    /// <summary>
    /// Chờ included updater thoát; mỗi event progress mới trong journal reset lại cửa sổ im lặng.
    /// </summary>
    /// <param name="process">Included updater đang được giám sát.</param>
    /// <param name="progress">Reporter đọc journal dùng chung giữa các process.</param>
    /// <param name="startedUtc">Thời điểm updater hiện tại bắt đầu; event cũ hơn bị bỏ qua.</param>
    /// <param name="idleTimeout">Số im lặng tối đa được phép trước khi coi như treo.</param>
    /// <exception cref="TimeoutException">Updater không ghi event mới trong <paramref name="idleTimeout"/>.</exception>
    internal static async Task WaitForIncludedExitAsync(Process process, UpdateProgressReporter progress,
        DateTime startedUtc, TimeSpan idleTimeout)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(progress);
        var started = new DateTimeOffset(startedUtc, TimeSpan.Zero);
        var lastSeen = progress.Events
            .Where(entry => entry.At > started)
            .Select(entry => entry.At)
            .DefaultIfEmpty(started)
            .Max();
        var deadline = DateTimeOffset.UtcNow.Add(idleTimeout);
        var nextEventScan = DateTimeOffset.UtcNow.AddSeconds(1);

        while (!process.HasExited)
        {
            await Task.Delay(50);
            var now = DateTimeOffset.UtcNow;
            // Journal đọc lại cả file; giữ nhịp 1s để tránh I/O dồn ép khi updater đang làm việc nặng.
            if (now >= nextEventScan)
            {
                nextEventScan = now.AddSeconds(1);
                var latest = progress.Events
                    .Where(entry => entry.At > lastSeen)
                    .Select(entry => entry.At)
                    .DefaultIfEmpty(lastSeen)
                    .Max();
                if (latest > lastSeen)
                {
                    lastSeen = latest;
                    deadline = now.Add(idleTimeout);
                }
            }

            if (now >= deadline)
            {
                throw new TimeoutException(
                    $"Included updater had no progress event for {idleTimeout}; last event at {lastSeen:O}.");
            }
        }
    }

    /// <summary>
    /// Chờ Owner terminal state cho handoff đã prepare. Không có overall deadline — drain hợp lệ
    /// có thể kéo dài indefinitely; giới hạn duy nhất là <c>pollFailures</c>: 30 lỗi poll LIÊN
    /// TIẾP — ngân sách theo SỐ LẦN, không phải wall-clock (poll fail nhanh chạm ngưỡng trong
    /// vài giây; chỉ khi mỗi poll treo đủ 10s mới mất tới ~5 phút). Owner chết/kẹt mạng thì
    /// phải có terminal, không chờ vô hạn.
    /// </summary>
    /// <param name="roleDirectory">Role directory của Owner, đọc bootstrap connection.</param>
    /// <param name="progress">Reporter ghi Readiness/HandoffWaiting vào journal chung.</param>
    /// <param name="clientFactory">Seam test: tạo handoff client thay vì gRPC từ bootstrap.</param>
    /// <exception cref="TimeoutException">30 poll lỗi liên tiếp (đã báo CancelHandoff trước).</exception>
    /// <exception cref="InvalidOperationException">Owner báo terminal state lỗi (Aborted/Faulted/RecoveryRequired).</exception>
    internal static async Task WaitForCommitAsync(string roleDirectory, UpdateProgressReporter progress,
        Func<string, Task<IOwnerHandoffClient>>? clientFactory = null)
    {
        IOwnerHandoffClient owner = clientFactory is not null
            ? await clientFactory(roleDirectory)
            : new OwnerControlGrpcClient(
                await new OwnerRoleBootstrap(roleDirectory).ReadCurrentAsync(OwnerRole.Updater));
        const int pollFailures = 30;
        var consecutivePollFailures = 0;
        var nextWaitingEventAt = DateTimeOffset.MinValue;
        try
        {
            while (true)
            {
                RouterBalancing.Contracts.Owner.V1.HandoffSnapshot snapshot;
                try
                {
                    // Một call gRPC không deadline có thể treo vĩnh viễn (channel tự reconnect kể cả
                    // khi server đã chết) — giới hạn mỗi poll 10s. Lỗi poll là tín hiệu tạm thời
                    // (Owner restart/mạng chập chờn): retry, không kết thúc lần chờ chỉ vì một poll.
                    snapshot = await owner.GetHandoffAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (Exception ex) when (ex is TimeoutException or RpcException)
                {
                    consecutivePollFailures++;
                    if (consecutivePollFailures < pollFailures)
                    {
                        await Task.Delay(100);
                        continue;
                    }
                    // Hết ngân sách lỗi: báo Owner controlled rollback trước khi bỏ cuộc.
                    await CancelAfterPollFailuresAsync(owner);
                    throw new TimeoutException(
                        $"Handoff poll failed {consecutivePollFailures} consecutive times; "
                        + "cancellation was requested. Last error: " + ex.Message);
                }
                consecutivePollFailures = 0;
                if (snapshot.State == "Committed")
                {
                    // Commit đã xảy ra trong production combined; ghi readiness để journal có bằng chứng
                    // trước khi supervisor chờ startup và không bị coi là im lặng.
                    progress.Report("Readiness", new { component = "Keeper" });
                    return;
                }
                if (snapshot.State is "Aborted" or "Faulted" or "RecoveryRequired")
                    throw new InvalidOperationException($"Handoff failed: {SensitiveDataRedactor.Redact(JsonSerializer.Serialize(snapshot))}");
                // HandoffWaiting feed đồng hồ idle-grace của supervisor trong lần chờ dài + quan sát
                // tiến bộ drain; throttle 15s để không làm phình journal.
                if (DateTimeOffset.UtcNow >= nextWaitingEventAt)
                {
                    nextWaitingEventAt = DateTimeOffset.UtcNow.AddSeconds(15);
                    progress.Report("HandoffWaiting", new
                    {
                        state = snapshot.State,
                        oldPending = snapshot.Old.PendingCount,
                        oldInFlight = snapshot.Old.InFlightCount,
                        oldUnsettled = snapshot.Old.UnsettledResponseCount,
                        newPending = snapshot.New.PendingCount,
                        newInFlight = snapshot.New.InFlightCount,
                        newUnsettled = snapshot.New.UnsettledResponseCount,
                    });
                }
                await Task.Delay(100);
            }
        }
        finally
        {
            if (owner is IDisposable disposable) disposable.Dispose();
        }
    }

    /// <summary>BEST-EFFORT cancel sau khi hết ngân sách poll lỗi; lỗi cancel không thay thế TimeoutException.</summary>
    private static async Task CancelAfterPollFailuresAsync(IOwnerHandoffClient owner)
    {
        try
        {
            await owner.CancelHandoffAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Handoff cancel after poll failures failed: {ex.Message}");
        }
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
