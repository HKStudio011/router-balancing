using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Runtime.Versioning;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Contracts.Readiness;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Update;

namespace RouterBalancing.Updater;

/// <summary>Process identity chống PID reuse cho App được updater sở hữu.</summary>
public sealed record ComponentProcessIdentity(int ProcessId, long StartedUtcTicks, string ExecutablePath);

/// <summary>Backend evidence phải giữ nguyên trong App-only update.</summary>
public sealed record ComponentBackendEvidence(int OwnerProcessId, int KeeperProcessId, string PublicSocket,
    bool DispatchAllowed = true);

/// <summary>Exact-process operations cho component updater.</summary>
public static class ComponentUpdateProcess
{
    /// <summary>Start App, capture identity ngay sau spawn rồi mới chờ Dashboard ACK.</summary>
    [SupportedOSPlatform("windows")]
    public static async Task<int> StartAppAndWaitAsync(ProcessStartInfo start,
        Action<ComponentProcessIdentity> captureIdentity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(captureIdentity);
        var readiness = AppReadinessLaunch.Create();
        AppReadinessPipe.ConfigureForProcessStart(start, readiness);
        if (!start.Environment.TryGetValue("WEBVIEW2_USER_DATA_FOLDER", out var webviewDirectory)
            || string.IsNullOrEmpty(webviewDirectory))
        {
            var runtime = start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"]
                ?? start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"];
            if (!string.IsNullOrEmpty(runtime))
                start.Environment["WEBVIEW2_USER_DATA_FOLDER"] = Path.Combine(runtime, "webview2");
        }
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Application process could not be started.");
        using var output = new OwnerOutputBuffer(process);
        try
        {
            captureIdentity(new ComponentProcessIdentity(process.Id,
                process.StartTime.ToUniversalTime().Ticks,
                process.MainModule?.FileName ?? start.FileName));
            await AppReadinessPipe.WaitForAcknowledgementAsync(
                readiness, process, TimeSpan.FromSeconds(60), cancellationToken);
            return process.Id;
        }
        catch
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            Console.Error.WriteLine(SensitiveDataRedactor.Redact(output.Snapshot()));
            throw;
        }
    }

    /// <summary>Attach Owner vào Keeper hiện có và chờ public listener của đúng Owner PID.</summary>
    [SupportedOSPlatform("windows")]
    public static async Task<int> StartOwnerAndWaitAsync(ProcessStartInfo start, GenerationBootstrap reconnect,
        Action<ComponentProcessIdentity> captureIdentity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(reconnect);
        ArgumentNullException.ThrowIfNull(captureIdentity);
        start.RedirectStandardInput = true;
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Socket Owner could not be started.");
        try
        {
            captureIdentity(new ComponentProcessIdentity(process.Id,
                process.StartTime.ToUniversalTime().Ticks,
                process.MainModule?.FileName ?? start.FileName));
            await GenerationReconnect.WriteAsync(process.StandardInput.BaseStream, reconnect);
            process.StandardInput.Close();
            await LegacyProcessReadiness.WaitAsync(process, TimeSpan.FromSeconds(60), cancellationToken);
            return process.Id;
        }
        catch
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            throw;
        }
    }

    /// <summary>Dừng đúng App identity; identity lệch làm update fail closed và không kill process khác.</summary>
    public static async Task StopAsync(ComponentProcessIdentity identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        Process process;
        try { process = Process.GetProcessById(identity.ProcessId); }
        catch (ArgumentException) { return; }
        using (process)
        {
            try
            {
                if (process.HasExited) return;
                var executable = process.MainModule?.FileName;
                // Natural exit giữa identity read: MainModule có thể null; process sống thiếu path vẫn reject.
                if (executable is null && process.HasExited) return;
                var identityMatches = process.StartTime.ToUniversalTime().Ticks == identity.StartedUtcTicks
                    && !string.IsNullOrWhiteSpace(executable)
                    && string.Equals(Path.GetFullPath(executable), Path.GetFullPath(identity.ExecutablePath),
                        StringComparison.OrdinalIgnoreCase);
                if (!identityMatches) throw new InvalidDataException("App process identity does not match.");
                // App-only: Owner/Keeper là descendants cần sống tiếp, không kill cả process tree.
                process.Kill();
            }
            catch (InvalidOperationException) when (process.HasExited) { return; }
            // Sau Kill phải chờ exact process exit kể cả cancellation để rollback không start trùng listener.
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}

/// <summary>Áp dụng App-only package mà không restart hoặc thay đổi Owner/Keeper.</summary>
public sealed class ComponentUpdateExecutor
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
    };
    private readonly string _installRoot;
    private readonly Func<ProcessStartInfo, Action<ComponentProcessIdentity>, CancellationToken, Task<int>> _startAppAndWaitAsync;
    private readonly Func<ComponentProcessIdentity, CancellationToken, Task> _stopAppAndWaitAsync;
    private readonly Func<CancellationToken, Task<ComponentBackendEvidence>> _readBackendEvidenceAsync;
    private readonly UpdateProgressReporter _progress;

    /// <summary>Lỗi operation gốc để diagnostics không mất readiness/cleanup cause.</summary>
    public Exception? LastError { get; private set; }

    /// <summary>Khởi tạo executor với process/readiness và backend probes do caller sở hữu.</summary>
    public ComponentUpdateExecutor(string installRoot,
        Func<ProcessStartInfo, Action<ComponentProcessIdentity>, CancellationToken, Task<int>> startAppAndWaitAsync,
        Func<ComponentProcessIdentity, CancellationToken, Task> stopAppAndWaitAsync,
        Func<CancellationToken, Task<ComponentBackendEvidence>> readBackendEvidenceAsync,
        UpdateProgressReporter? progress = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        _installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
        _startAppAndWaitAsync = startAppAndWaitAsync ?? throw new ArgumentNullException(nameof(startAppAndWaitAsync));
        _stopAppAndWaitAsync = stopAppAndWaitAsync ?? throw new ArgumentNullException(nameof(stopAppAndWaitAsync));
        _readBackendEvidenceAsync = readBackendEvidenceAsync
            ?? throw new ArgumentNullException(nameof(readBackendEvidenceAsync));
        _progress = progress ?? (Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY")
            is { Length: > 0 } runtime
            ? new UpdateProgressReporter(Path.Combine(runtime, "update-progress.jsonl"))
            : new UpdateProgressReporter());
    }

    /// <summary>Swap App sau prevalidation; restore App/manifest cũ nếu candidate không sẵn sàng.</summary>
    public Task<ComponentUpdateOutcome> ExecuteAppOnlyAsync(ComponentUpdateManifest manifest,
        string candidateRoot, ComponentProcessIdentity app, CancellationToken cancellationToken) =>
        ExecuteAppCoreAsync(manifest, candidateRoot, app, cancellationToken, combined: false);

    /// <summary>Chạy App cuối trong combined plan sau khi stable backend đã khớp final candidate.</summary>
    public Task<ComponentUpdateOutcome> ExecuteCombinedAppAsync(ComponentUpdateManifest manifest,
        string candidateRoot, ComponentProcessIdentity app, CancellationToken cancellationToken) =>
        ExecuteAppCoreAsync(manifest, candidateRoot, app, cancellationToken, combined: true);

    private async Task<ComponentUpdateOutcome> ExecuteAppCoreAsync(ComponentUpdateManifest manifest,
        string candidateRoot, ComponentProcessIdentity app, CancellationToken cancellationToken, bool combined)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrEmpty(candidateRoot);
        ArgumentNullException.ThrowIfNull(app);
        _progress.Report("ComponentUpdate", new { component = "App" });
        var candidateDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidateRoot));
        var actions = ComponentUpdatePlanner.Build(manifest).Actions;
        if ((!combined && (actions.Count != 1 || actions[0].Kind != ComponentUpdateActionKind.ApplyApp
                || actions[0].Component != ComponentKind.App))
            || (combined && (actions.Count < 2 || actions[^1].Kind != ComponentUpdateActionKind.ApplyApp
                || actions[^1].Component != ComponentKind.App)))
        {
            throw new InvalidDataException(combined
                ? "Executor only accepts App as the last action of a combined plan."
                : "Executor only accepts an App-only plan.");
        }

        var candidate = GenerationBundleManifestLoader.LoadAndValidate(
            candidateDirectory, manifest.ReleaseId, "win-x64");
        ValidateDiskManifest(candidateDirectory, manifest);
        var current = GenerationBundleManifestLoader.LoadAndValidate(
            _installRoot, ReadReleaseId(_installRoot), "win-x64");
        var appComponent = manifest.Components.Single(component => component.Kind == ComponentKind.App);
        ValidateComponents(appComponent, candidate, current);

        var parent = Directory.GetParent(_installRoot)?.FullName
            ?? throw new InvalidDataException("Install root has no parent for update staging.");
        var work = Path.Combine(parent, ".rb-app-update-" + Guid.NewGuid().ToString("N"));
        var stagedApp = Path.Combine(work, "App-new");
        var backupApp = Path.Combine(work, "App-old");
        byte[] candidateComponentManifest;
        byte[] currentBundle;
        byte[]? currentComponentManifest;
        ComponentBackendEvidence backendBefore;
        try
        {
            CopyDirectory(Path.Combine(candidateDirectory, "App"), stagedApp);
            ValidateStagedApp(stagedApp, appComponent.Files);
            candidateComponentManifest = File.ReadAllBytes(Path.Combine(candidateDirectory, "component-manifest.json"));
            currentBundle = File.ReadAllBytes(Path.Combine(_installRoot, "bundle.json"));
            var currentComponentPath = Path.Combine(_installRoot, "component-manifest.json");
            currentComponentManifest = File.Exists(currentComponentPath)
                ? File.ReadAllBytes(currentComponentPath) : null;
            backendBefore = await _readBackendEvidenceAsync(cancellationToken);
        }
        catch
        {
            DeleteDirectory(work);
            throw;
        }

        var appStopped = false;
        var backupCreated = false;
        ComponentProcessIdentity? candidateIdentity = null;
        var backendChanged = false;
        try
        {
            if (app.ProcessId != 0)
            {
                await _stopAppAndWaitAsync(app, cancellationToken);
                appStopped = true;
            }
            MoveDirectory(Path.Combine(_installRoot, "App"), backupApp);
            backupCreated = true;
            MoveDirectory(stagedApp, Path.Combine(_installRoot, "App"));
            // component-manifest nằm trong bundle nên ghi trước; bundle recompute từ install disk
            // vì root bootstrap thuộc install (hash root candidate không bao giờ khớp install).
            File.WriteAllBytes(Path.Combine(_installRoot, "component-manifest.json"), candidateComponentManifest);
            BundleManifestWriter.Write(_installRoot, candidate);
            var start = CreateStartInfo(Path.Combine(_installRoot, "App", "router-balancing.exe"));
            _ = await _startAppAndWaitAsync(start, identity => candidateIdentity = identity, cancellationToken);
            var backendAfter = await _readBackendEvidenceAsync(cancellationToken);
            if (backendAfter != backendBefore)
            {
                backendChanged = true;
                throw new InvalidOperationException("Backend evidence changed during an App-only update.");
            }
            _progress.Report("Readiness", new { component = "App" });
            try { DeleteDirectory(work); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LastError = ex;
                return ComponentUpdateOutcome.RecoveryRequired;
            }
            return ComponentUpdateOutcome.Committed;
        }
        catch (Exception ex)
        {
            LastError = ex;
            _progress.Report("Rollback", new { component = "App" });
            var restored = await TryRestoreAsync(appStopped, backupCreated, candidateIdentity, backupApp, work,
                currentBundle, currentComponentManifest, backendBefore);
            return restored && !backendChanged
                ? ComponentUpdateOutcome.RolledBack
                : ComponentUpdateOutcome.RecoveryRequired;
        }
    }

    private static void ValidateDiskManifest(string candidateDirectory, ComponentUpdateManifest planned)
    {
        ComponentUpdateManifest? disk;
        try
        {
            disk = JsonSerializer.Deserialize<ComponentUpdateManifest>(File.ReadAllText(
                Path.Combine(candidateDirectory, "component-manifest.json")), ManifestJsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Candidate component manifest is invalid.", ex);
        }
        if (disk is null || disk.ReleaseId != planned.ReleaseId
            || disk.ProtocolMajor != planned.ProtocolMajor
            || disk.ProtocolMinorMinimum != planned.ProtocolMinorMinimum
            || disk.ProtocolMinorMaximum != planned.ProtocolMinorMaximum
            || disk.Components.Count != planned.Components.Count)
        {
            throw new InvalidDataException("Candidate component manifest does not match the plan.");
        }
        foreach (var expected in planned.Components)
        {
            var matching = disk.Components.Where(component => component.Kind == expected.Kind).ToArray();
            if (matching.Length != 1) throw new InvalidDataException("Candidate component identities are invalid.");
            var actual = matching[0];
            if (actual.Changed != expected.Changed || actual.Version != expected.Version
                || !SameFiles(expected.Files, actual.Files))
            {
                throw new InvalidDataException("Candidate component manifest does not match the plan.");
            }
        }
    }

    private static void ValidateComponents(ComponentPayload appComponent,
        GenerationBundleManifest candidate, GenerationBundleManifest current)
    {
        var candidateApp = candidate.Files.Where(file => IsApp(file.Path)).ToArray();
        if (!SameFiles(appComponent.Files, candidateApp))
            throw new InvalidDataException("App component files do not match the candidate bundle.");

        // File mức root thuộc install (bootstrap rebuild mỗi release nên hash không bao giờ khớp) —
        // chỉ so sánh component payload (Owner/Keeper) để phát hiện package App-only kéo theo
        // backend khác biệt.
        var candidateStable = candidate.Files.Where(file => !IsApp(file.Path) && !IsComponentManifest(file.Path)
            && file.Path.Contains('/')).ToArray();
        var currentStable = current.Files.Where(file => !IsApp(file.Path) && !IsComponentManifest(file.Path)
            && file.Path.Contains('/')).ToArray();
        if (!SameFiles(currentStable, candidateStable))
            throw new InvalidDataException("App-only candidate changes a non-App payload file.");
    }

    private static bool SameFiles(IEnumerable<ComponentFile> expected,
        IEnumerable<GenerationBundleFile> actual)
    {
        var expectedArray = expected.ToArray();
        var actualArray = actual.ToArray();
        if (expectedArray.Length != actualArray.Length
            || expectedArray.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != expectedArray.Length
            || actualArray.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != actualArray.Length)
            return false;
        var actualByPath = actualArray.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        return expectedArray.All(file => actualByPath.TryGetValue(file.Path, out var candidate)
            && candidate.Sha256.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase));
    }

    private static bool SameFiles(IEnumerable<GenerationBundleFile> expected,
        IEnumerable<GenerationBundleFile> actual)
    {
        var expectedArray = expected.ToArray();
        var actualArray = actual.ToArray();
        if (expectedArray.Length != actualArray.Length
            || expectedArray.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != expectedArray.Length
            || actualArray.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != actualArray.Length)
            return false;
        var actualByPath = actualArray.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        return expectedArray.All(file => actualByPath.TryGetValue(file.Path, out var candidate)
            && candidate.Sha256.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase));
    }

    private static bool SameFiles(IEnumerable<ComponentFile> expected,
        IEnumerable<ComponentFile> actual)
    {
        var expectedArray = expected.ToArray();
        var actualArray = actual.ToArray();
        if (expectedArray.Length != actualArray.Length
            || expectedArray.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != expectedArray.Length
            || actualArray.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != actualArray.Length)
            return false;
        var actualByPath = actualArray.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        return expectedArray.All(file => actualByPath.TryGetValue(file.Path, out var candidate)
            && candidate.Sha256.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase));
    }

    private static void ValidateStagedApp(string stagedApp, IEnumerable<ComponentFile> expected)
    {
        var actual = Directory.EnumerateFiles(stagedApp, "*", SearchOption.AllDirectories)
            .Select(path => new GenerationBundleFile(
                "App/" + Path.GetRelativePath(stagedApp, path).Replace('\\', '/'),
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant()))
            .ToArray();
        if (!SameFiles(expected, actual)) throw new InvalidDataException("Staged App payload is incomplete or changed.");
    }

    private static bool IsApp(string path) => path.StartsWith("App/", StringComparison.Ordinal);
    private static bool IsComponentManifest(string path) =>
        path.Equals("component-manifest.json", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> TryRestoreAsync(bool appStopped, bool backupCreated,
        ComponentProcessIdentity? candidateIdentity, string backupApp, string work,
        byte[] currentBundle, byte[]? currentComponentManifest, ComponentBackendEvidence backendBefore)
    {
        if (!appStopped) return false;
        try
        {
            if (candidateIdentity is not null)
                await _stopAppAndWaitAsync(candidateIdentity, CancellationToken.None);
            if (backupCreated)
            {
                var currentApp = Path.Combine(_installRoot, "App");
                if (Directory.Exists(currentApp)) Directory.Delete(currentApp, recursive: true);
                MoveDirectory(backupApp, currentApp);
            }
            File.WriteAllBytes(Path.Combine(_installRoot, "bundle.json"), currentBundle);
            var componentPath = Path.Combine(_installRoot, "component-manifest.json");
            if (currentComponentManifest is null) File.Delete(componentPath);
            else File.WriteAllBytes(componentPath, currentComponentManifest);
            _ = await _startAppAndWaitAsync(CreateStartInfo(
                Path.Combine(_installRoot, "App", "router-balancing.exe")), _ => { }, CancellationToken.None);
            var backend = await _readBackendEvidenceAsync(CancellationToken.None);
            if (backend != backendBefore) return false;
            DeleteDirectory(work);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static ProcessStartInfo CreateStartInfo(string appExecutable) => new()
    {
        FileName = appExecutable,
        WorkingDirectory = Path.GetDirectoryName(appExecutable)!,
        UseShellExecute = false,
    };

    private static string ReadReleaseId(string root)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "bundle.json")));
        return (document.RootElement.TryGetProperty("releaseId", out var camel)
                ? camel.GetString()
                : document.RootElement.GetProperty("ReleaseId").GetString())
            ?? throw new InvalidDataException("Current bundle has no release identity.");
    }

    private static void MoveDirectory(string source, string destination)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Windows có thể nhả handle trễ sau exact-PID stop; chỉ retry ngắn rồi fail closed.
                if (attempt >= 19) throw;
                Thread.Sleep(100);
            }
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: false);
        }
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }
}
