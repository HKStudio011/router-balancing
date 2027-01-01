using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.Contracts.Readiness;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Update;
using RouterBalancing.SocketOwner.ControlPlane;

namespace RouterBalancing.Updater;

/// <summary>Production component dispatcher: executors sở hữu từng readiness/outcome boundary.</summary>
[SupportedOSPlatform("windows")]
internal static class ComponentUpdateRunner
{
    /// <summary>
    /// Exit code cho failure trước mọi mutation (validate/prepare/preflight): không có
    /// backup/commit nào được tạo ra nên supervisor không được giết hay rollback
    /// component — xem <see cref="SupervisedUpdateRunner.IsNoMutationFailure"/>.
    /// </summary>
    internal const int NoMutationFailureExitCode = 2;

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
        var roleDirectory = Required("--owner-role-directory");
        var currentPayloadRoot = Path.GetFullPath(Required("--current-payload-root"));
        var runtimeDirectory = values.GetValueOrDefault("--runtime-directory")
            ?? Directory.GetParent(roleDirectory)?.FullName
            ?? throw new InvalidDataException("Runtime directory is missing.");
        var progress = UpdateProgressReporter.ForRoleDirectory(roleDirectory);
        var outcome = ComponentUpdateOutcome.RecoveryRequired;
        var webviewQuarantine = Path.Combine(runtimeDirectory, "legacy-webview2-quarantine");
        var webviewQuarantined = false;
        try
        {
            webviewQuarantined = PreviousReleaseRecovery.QuarantineWebViewRuntime(
                currentPayloadRoot, webviewQuarantine);
            var zip = Required("--zip");
            var signature = Required("--signature");
            var publicKey = Required("--public-key");
            var releaseId = Required("--release-id");
            var stagingRoot = Required("--staging-root");
            var candidateRoot = values.TryGetValue("--prepared-root", out var prepared)
                ? Path.GetFullPath(prepared)
                : PackageUpdateSupervisor.Prepare(zip, signature, releaseId,
                    stagingRoot, publicKey).StagingDirectory;
            var manifest = JsonSerializer.Deserialize<ComponentUpdateManifest>(
                File.ReadAllText(Path.Combine(candidateRoot, "component-manifest.json")), ManifestJsonOptions)
                ?? throw new InvalidDataException("Candidate component manifest is missing.");
            var actions = ComponentUpdatePlanner.Build(manifest).Actions;
            if (actions.Count == 0) throw new InvalidDataException("Component update plan is empty.");

            var publicPort = int.Parse(values.GetValueOrDefault("--public-port") ?? "5280");
            var dataDirectory = values.GetValueOrDefault("--data-directory") ?? runtimeDirectory;
            var lanAccess = string.Equals(values.GetValueOrDefault("--lan-access"), "true", StringComparison.OrdinalIgnoreCase);
            var appExecutable = Path.Combine(currentPayloadRoot, "App", "router-balancing.exe");
            var ownerExecutable = Path.Combine(currentPayloadRoot, "Owner", "RouterBalancing.SocketOwner.exe");
            var app = ReadAppIdentity(values, appExecutable);
            var owner = CaptureIdentity(ownerExecutable) ?? new ComponentProcessIdentity(0, 0, ownerExecutable);
            if (actions.Any(action => action.Component == ComponentKind.Owner) && owner.ProcessId == 0)
                throw new InvalidDataException("Current Owner process identity is unavailable.");

            var roles = new OwnerRoleBootstrap(roleDirectory);
            async Task<ComponentBackendEvidence> ReadBackendEvidenceAsync(CancellationToken cancellationToken)
            {
                var liveOwner = CaptureIdentity(ownerExecutable)
                    ?? throw new InvalidDataException("Owner process evidence is unavailable.");
                var liveKeeper = CaptureKeeperIdentity(currentPayloadRoot, stagingRoot)
                    ?? throw new InvalidDataException("Keeper process evidence is unavailable.");
                using var client = new OwnerControlGrpcClient(
                    await roles.ReadCurrentAsync(OwnerRole.Ui, cancellationToken));
                var status = await client.GetStatusAsync(cancellationToken);
                var socket = LegacyProcessReadiness.GetListeningPorts(liveOwner.ProcessId).Contains(publicPort)
                    ? $"127.0.0.1:{publicPort}" : "missing";
                return new ComponentBackendEvidence(liveOwner.ProcessId, liveKeeper.ProcessId, socket,
                    status.DispatchAllowed);
            }

            var appExecutor = new ComponentUpdateExecutor(currentPayloadRoot,
                ComponentUpdateProcess.StartAppAndWaitAsync, ComponentUpdateProcess.StopAsync,
                ReadBackendEvidenceAsync, progress);
            using var control = new OwnerControlGrpcClient(await roles.ReadCurrentAsync(OwnerRole.Updater));
            var ownerExecutor = new OwnerUpdateExecutor(currentPayloadRoot, publicPort,
                ComponentUpdateProcess.StartOwnerAndWaitAsync, ComponentUpdateProcess.StopAsync,
                cancellationToken => control.PrepareOwnerUpdateAsync(cancellationToken),
                () => control.ResumeOwnerUpdateAsync(), ReadBackendEvidenceAsync,
                dataDirectory, runtimeDirectory, lanAccess, progress, publicKey);
            var keeperRequest = new PrepareHandoffRequest
            {
                ReleaseId = releaseId,
                FinalDirectory = candidateRoot,
                PackagePath = zip,
                SignaturePath = signature,
                PublicKeyBase64 = publicKey,
            };
            Task FinalizeLaunchAsync(PrepareHandoffRequest _) =>
                PersistStableLaunchAsync(currentPayloadRoot, runtimeDirectory, roleDirectory, releaseId, zip, signature,
                    publicKey, publicPort, lanAccess);

            CombinedUpdateExecutor? combined = null;
            if (actions.Count == 1 && actions[0].Component == ComponentKind.App)
            {
                outcome = await appExecutor.ExecuteAppOnlyAsync(manifest, candidateRoot, app, CancellationToken.None);
            }
            else if (actions.Count == 1 && actions[0].Component == ComponentKind.Owner)
            {
                outcome = await ownerExecutor.ExecuteOwnerOnlyAsync(manifest, candidateRoot, owner,
                    CancellationToken.None);
            }
            else
            {
                combined = new CombinedUpdateExecutor(currentPayloadRoot, ownerExecutor, appExecutor,
                    (combinedManifest, request, cancellationToken) => control.PrepareHandoffAsync(request),
                    () => SupervisedUpdateRunner.WaitForCommitAsync(roleDirectory, progress), FinalizeLaunchAsync, progress);
                outcome = await combined.ExecuteCombinedAsync(manifest, candidateRoot, keeperRequest,
                    owner, app, CancellationToken.None);
            }

            if (webviewQuarantined)
            {
                if (outcome is ComponentUpdateOutcome.Committed or ComponentUpdateOutcome.RolledBack)
                {
                    if (Directory.Exists(webviewQuarantine)) Directory.Delete(webviewQuarantine, recursive: true);
                }
                else
                {
                    PreviousReleaseRecovery.RestoreWebViewRuntime(currentPayloadRoot, webviewQuarantine);
                }
            }
            var error = outcome == ComponentUpdateOutcome.RecoveryRequired
                ? appExecutor.LastError ?? ownerExecutor.LastError ?? combined?.LastError
                : null;
            WriteOutcome(roleDirectory, progress, outcome, currentPayloadRoot,
                SensitiveDataRedactor.Redact(error?.ToString()));
            return outcome is ComponentUpdateOutcome.Committed or ComponentUpdateOutcome.RolledBack ? 0 : 1;
        }
        catch (Exception ex)
        {
            if (webviewQuarantined)
                PreviousReleaseRecovery.RestoreWebViewRuntime(currentPayloadRoot, webviewQuarantine);
            Console.Error.WriteLine($"Component update failed: {SensitiveDataRedactor.Redact(ex.ToString())}");
            WriteOutcome(roleDirectory, progress, ComponentUpdateOutcome.RecoveryRequired, currentPayloadRoot,
                SensitiveDataRedactor.Redact(ex.ToString()));
            // Mọi executor chỉ throw trước mutation (stage giữa đã catch và trả outcome;
            // CombinedUpdateExecutor chỉ throw khi backendCommitted=false và work đã dọn) —
            // exception tại đây nghĩa là không có gì để rollback, supervisor không được kill.
            return NoMutationFailureExitCode;
        }
    }

    private static ComponentProcessIdentity ReadAppIdentity(IReadOnlyDictionary<string, string> values,
        string executable)
    {
        if (!int.TryParse(values.GetValueOrDefault("--old-app-pid"), out var pid) || pid <= 0)
            return new ComponentProcessIdentity(0, 0, executable);
        _ = long.TryParse(values.GetValueOrDefault("--old-app-started-utc-ticks"), out var ticks);
        return new ComponentProcessIdentity(pid, ticks, executable);
    }

    private static ComponentProcessIdentity? CaptureIdentity(string executable)
    {
        var expected = Path.GetFullPath(executable);
        var matches = new List<ComponentProcessIdentity>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (!string.Equals(process.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase))
                    continue;
                matches.Add(new ComponentProcessIdentity(process.Id,
                    process.StartTime.ToUniversalTime().Ticks, expected));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Process vừa exit hoặc không đọc được identity không được giữ làm candidate.
            }
            finally
            {
                process.Dispose();
            }
        }
        return matches.Count switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new InvalidDataException($"Multiple processes match {expected}."),
        };
    }

    private static ComponentProcessIdentity? CaptureKeeperIdentity(string currentPayloadRoot, string stagingRoot)
    {
        var roots = new[] { Path.GetFullPath(currentPayloadRoot), Path.GetFullPath(stagingRoot) }
            .Select(root => root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).ToArray();
        var matches = new List<ComponentProcessIdentity>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var executable = process.MainModule?.FileName;
                if (executable is null || !string.Equals(Path.GetFileName(executable), "RouterBalancing.Keeper.exe",
                        StringComparison.OrdinalIgnoreCase)
                    || !roots.Any(root => executable.StartsWith(root, StringComparison.OrdinalIgnoreCase)))
                    continue;
                matches.Add(new ComponentProcessIdentity(process.Id,
                    process.StartTime.ToUniversalTime().Ticks, executable));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Process vừa exit không được dùng làm evidence.
            }
            finally
            {
                process.Dispose();
            }
        }
        return matches.Count switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new InvalidDataException("Multiple active Keeper processes match the update roots."),
        };
    }

    private static Task PersistStableLaunchAsync(string currentPayloadRoot, string runtimeDirectory,
        string roleDirectory, string releaseId, string package, string signature, string publicKey, int port,
        bool lanAccess)
    {
        Directory.CreateDirectory(runtimeDirectory);
        var owner = Path.Combine(currentPayloadRoot, "Owner", "RouterBalancing.SocketOwner.exe");
        File.WriteAllText(Path.Combine(runtimeDirectory, "owner-launch.json"), JsonSerializer.Serialize(new
        {
            ownerExecutablePath = owner,
            generationDirectory = currentPayloadRoot,
            packagePath = package,
            signaturePath = signature,
            publicKeyBase64 = publicKey,
            port,
            roleDirectory,
            lanAccess,
            currentPayload = true,
        }));
        File.WriteAllText(Path.Combine(runtimeDirectory, "current-generation.json"), JsonSerializer.Serialize(new
        {
            releaseId,
            generationDirectory = currentPayloadRoot,
        }));
        return Task.CompletedTask;
    }

    private static void WriteOutcome(string roleDirectory, UpdateProgressReporter progress,
        ComponentUpdateOutcome outcome, string finalDirectory, string? error = null)
    {
        progress.Complete(outcome is ComponentUpdateOutcome.Committed or ComponentUpdateOutcome.RolledBack, outcome);
        Directory.CreateDirectory(roleDirectory);
        var path = Path.Combine(roleDirectory, "component-update-result.json");
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new { state = outcome.ToString(), finalDirectory, error }));
        File.Move(temporary, path, overwrite: true);
    }

    private static Dictionary<string, string> ParseArguments(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 1; index < args.Length; index += 2)
        {
            if (index + 1 >= args.Length) throw new ArgumentException("Component arguments must be name/value pairs.");
            values[args[index]] = args[index + 1];
        }
        return values;
    }
}
