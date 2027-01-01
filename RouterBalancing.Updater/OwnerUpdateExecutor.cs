using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.Core.Update;

namespace RouterBalancing.Updater;

/// <summary>Owner-only update với planned disconnect và attach vào cùng Keeper.</summary>
public sealed class OwnerUpdateExecutor
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
    };
    private readonly string _installRoot;
    private readonly int _publicPort;
    private readonly Func<ProcessStartInfo, GenerationBootstrap, Action<ComponentProcessIdentity>,
        CancellationToken, Task<int>> _startOwnerAndWaitAsync;
    private readonly Func<ComponentProcessIdentity, CancellationToken, Task> _stopOwnerAndWaitAsync;
    private readonly Func<CancellationToken, Task<GenerationBootstrap>> _beginUpdateAsync;
    private readonly Func<Task<Acknowledgement>> _resumeUpdateAsync;
    private readonly Func<CancellationToken, Task<ComponentBackendEvidence>> _readBackendEvidenceAsync;
    private readonly string? _dataDirectory;
    private readonly string? _runtimeDirectory;
    private readonly bool _lanAccess;
    private readonly string? _releasePublicKey;
    private readonly UpdateProgressReporter _progress;

    /// <summary>Lỗi operation gốc trước khi rollback được thử; không chứa capability.</summary>
    public Exception? LastError { get; private set; }

    /// <summary>Khởi tạo executor với Owner process và control probes do caller sở hữu.</summary>
    public OwnerUpdateExecutor(string installRoot, int publicPort,
        Func<ProcessStartInfo, GenerationBootstrap, Action<ComponentProcessIdentity>, CancellationToken, Task<int>> startOwnerAndWaitAsync,
        Func<ComponentProcessIdentity, CancellationToken, Task> stopOwnerAndWaitAsync,
        Func<CancellationToken, Task<GenerationBootstrap>> beginUpdateAsync,
        Func<Task<Acknowledgement>> resumeUpdateAsync,
        Func<CancellationToken, Task<ComponentBackendEvidence>> readBackendEvidenceAsync,
        string? dataDirectory = null, string? runtimeDirectory = null, bool lanAccess = false,
        UpdateProgressReporter? progress = null, string? releasePublicKey = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        if (publicPort is <= 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(publicPort));
        _installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
        _publicPort = publicPort;
        _startOwnerAndWaitAsync = startOwnerAndWaitAsync ?? throw new ArgumentNullException(nameof(startOwnerAndWaitAsync));
        _stopOwnerAndWaitAsync = stopOwnerAndWaitAsync ?? throw new ArgumentNullException(nameof(stopOwnerAndWaitAsync));
        _beginUpdateAsync = beginUpdateAsync ?? throw new ArgumentNullException(nameof(beginUpdateAsync));
        _resumeUpdateAsync = resumeUpdateAsync ?? throw new ArgumentNullException(nameof(resumeUpdateAsync));
        _readBackendEvidenceAsync = readBackendEvidenceAsync
            ?? throw new ArgumentNullException(nameof(readBackendEvidenceAsync));
        _dataDirectory = dataDirectory;
        _runtimeDirectory = runtimeDirectory;
        _lanAccess = lanAccess;
        _releasePublicKey = releasePublicKey;
        _progress = progress ?? (Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY")
            is { Length: > 0 } runtime
            ? new UpdateProgressReporter(Path.Combine(runtime, "update-progress.jsonl"))
            : new UpdateProgressReporter());
    }

    /// <summary>Swap Owner sau drain; restore Owner cũ nếu candidate không reconnect được.</summary>
    public async Task<ComponentUpdateOutcome> ExecuteOwnerOnlyAsync(ComponentUpdateManifest manifest,
        string candidateRoot, ComponentProcessIdentity owner, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrEmpty(candidateRoot);
        ArgumentNullException.ThrowIfNull(owner);
        _progress.Report("ComponentUpdate", new { component = "Owner" });
        var candidateDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidateRoot));
        var actions = ComponentUpdatePlanner.Build(manifest).Actions;
        if (actions.Count != 1 || actions[0].Kind != ComponentUpdateActionKind.OwnerReconnect
            || actions[0].Component != ComponentKind.Owner)
            throw new InvalidDataException("Executor only accepts an Owner-only plan.");
        if (manifest.ReleaseId != ReadReleaseId(candidateDirectory))
            throw new InvalidDataException("Candidate release identities do not match.");
        foreach (var kind in Enum.GetValues<ComponentKind>())
        {
            if (manifest.Components.Count(component => component.Kind == kind) != 1)
                throw new InvalidDataException("Every component must have exactly one manifest entry.");
        }
        ValidateDiskManifest(candidateDirectory, manifest);
        var candidate = GenerationBundleManifestLoader.LoadAndValidate(
            candidateDirectory, manifest.ReleaseId, "win-x64");
        var current = GenerationBundleManifestLoader.LoadAndValidate(
            _installRoot, ReadReleaseId(_installRoot), "win-x64");
        var candidateStable = candidate.Files.Where(file => !IsComponentPath(file.Path)
            && !IsComponentManifest(file.Path)).ToArray();
        var currentStable = current.Files.Where(file => !IsComponentPath(file.Path)
            && !IsComponentManifest(file.Path)).ToArray();
        if (!SameFiles(currentStable, candidateStable))
            throw new InvalidDataException("Owner-only candidate changes stable root payload.");
        foreach (var component in manifest.Components)
        {
            var prefix = ComponentPrefix(component.Kind);
            var candidateFiles = candidate.Files.Where(file => file.Path.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            if (!SameFiles(component.Files, candidateFiles))
                throw new InvalidDataException($"Component files do not match the candidate bundle: {component.Kind}.");
            if (!component.Changed)
            {
                if (component.Files.Count == 0)
                    throw new InvalidDataException($"Unchanged component has no evidence: {component.Kind}.");
                var currentFiles = current.Files.Where(file => file.Path.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
                if (!SameFiles(component.Files, currentFiles))
                    throw new InvalidDataException($"Unchanged component differs from current payload: {component.Kind}.");
            }
        }

        var parent = Directory.GetParent(_installRoot)?.FullName
            ?? throw new InvalidDataException("Install root has no parent for update staging.");
        var work = Path.Combine(parent, ".rb-owner-update-" + Guid.NewGuid().ToString("N"));
        var stagedOwner = Path.Combine(work, "Owner-new");
        var backupOwner = Path.Combine(work, "Owner-old");
        var ownerComponent = manifest.Components.Single(component => component.Kind == ComponentKind.Owner);
        byte[] candidateComponentManifest;
        byte[] currentBundle;
        byte[]? currentComponentManifest;
        GenerationBootstrap reconnect;
        ComponentBackendEvidence backendBefore;
        try
        {
            CopyDirectory(Path.Combine(candidateDirectory, "Owner"), stagedOwner);
            ValidateStagedOwner(stagedOwner, ownerComponent.Files);
            candidateComponentManifest = File.ReadAllBytes(Path.Combine(candidateDirectory, "component-manifest.json"));
            currentBundle = File.ReadAllBytes(Path.Combine(_installRoot, "bundle.json"));
            var currentComponentPath = Path.Combine(_installRoot, "component-manifest.json");
            currentComponentManifest = File.Exists(currentComponentPath)
                ? File.ReadAllBytes(currentComponentPath) : null;
            reconnect = await _beginUpdateAsync(cancellationToken);
            backendBefore = await _readBackendEvidenceAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _ = await ResumeAndCleanupAsync(work, ex);
            throw;
        }

        var ownerStopped = false;
        var backupCreated = false;
        ComponentProcessIdentity? candidateIdentity = null;
        var backendChanged = false;
        try
        {
            try
            {
                await _stopOwnerAndWaitAsync(owner, cancellationToken);
                ownerStopped = true;
            }
            catch (Exception ex)
            {
                try
                {
                    await _stopOwnerAndWaitAsync(owner, CancellationToken.None);
                    ownerStopped = true;
                }
                catch (Exception reconcileException)
                {
                    var recovered = await ResumeAndCleanupAsync(work,
                        new AggregateException(ex, reconcileException));
                    return recovered ? ComponentUpdateOutcome.RolledBack : ComponentUpdateOutcome.RecoveryRequired;
                }
                LastError = ex;
                var restored = await TryRestoreAsync(ownerStopped, backupCreated, candidateIdentity, reconnect,
                    backupOwner, work, currentBundle, currentComponentManifest, backendBefore);
                return restored ? ComponentUpdateOutcome.RolledBack : ComponentUpdateOutcome.RecoveryRequired;
            }
            MoveDirectory(Path.Combine(_installRoot, "Owner"), backupOwner);
            backupCreated = true;
            MoveDirectory(stagedOwner, Path.Combine(_installRoot, "Owner"));
            // component-manifest nằm trong bundle nên ghi trước; bundle recompute từ install disk
            // vì root bootstrap thuộc install (hash root candidate không bao giờ khớp install).
            File.WriteAllBytes(Path.Combine(_installRoot, "component-manifest.json"), candidateComponentManifest);
            BundleManifestWriter.Write(_installRoot, candidate);
            var start = CreateStartInfo(reconnect);
            _ = await _startOwnerAndWaitAsync(start, reconnect,
                identity => candidateIdentity = identity, cancellationToken);
            var backendAfter = await _readBackendEvidenceAsync(cancellationToken);
            if (!BackendMatches(backendBefore, backendAfter))
            {
                backendChanged = true;
                throw new InvalidOperationException("Keeper or public listener evidence changed during Owner update.");
            }
            _progress.Report("Readiness", new { component = "Owner" });
            try { DeleteDirectory(work); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ComponentUpdateOutcome.RecoveryRequired;
            }
            return ComponentUpdateOutcome.Committed;
        }
        catch (Exception ex)
        {
            LastError = ex;
            _progress.Report("Rollback", new { component = "Owner" });
            var restored = await TryRestoreAsync(ownerStopped, backupCreated, candidateIdentity, reconnect,
                backupOwner, work, currentBundle, currentComponentManifest, backendBefore);
            return restored && !backendChanged
                ? ComponentUpdateOutcome.RolledBack
                : ComponentUpdateOutcome.RecoveryRequired;
        }
    }

    private ProcessStartInfo CreateStartInfo(GenerationBootstrap reconnect)
    {
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(_installRoot, "Owner", "RouterBalancing.SocketOwner.exe"),
            WorkingDirectory = Path.Combine(_installRoot, "Owner"),
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList =
            {
                "--generation-dir", _installRoot,
                "--current-payload", "true",
                "--attach-keeper", "true",
                "--port", _publicPort.ToString(),
            },
        };
        if (_lanAccess)
        {
            start.ArgumentList.Add("--lan-access");
            start.ArgumentList.Add("true");
        }
        if (_dataDirectory is not null) start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = _dataDirectory;
        if (_runtimeDirectory is not null) start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = _runtimeDirectory;
        if (_releasePublicKey is not null) start.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = _releasePublicKey;
        return start;
    }

    private async Task<bool> ResumeAndCleanupAsync(string work, Exception operationError)
    {
        var errors = new List<Exception> { operationError };
        try { await _resumeUpdateAsync(); }
        catch (Exception ex) { errors.Add(ex); }
        try { DeleteDirectory(work); }
        catch (Exception ex) { errors.Add(ex); }
        // Cleanup/resume phải được thử cả hai nhưng không được che mất operation gốc.
        LastError = errors.Count == 1 ? operationError : new AggregateException(errors);
        return errors.Count == 1;
    }

    private async Task<bool> TryRestoreAsync(bool ownerStopped, bool backupCreated,
        ComponentProcessIdentity? candidateIdentity, GenerationBootstrap reconnect, string backupOwner,
        string work, byte[] currentBundle, byte[]? currentComponentManifest,
        ComponentBackendEvidence backendBefore)
    {
        try
        {
            if (candidateIdentity is not null)
                await _stopOwnerAndWaitAsync(candidateIdentity, CancellationToken.None);
            if (backupCreated)
            {
                var currentOwner = Path.Combine(_installRoot, "Owner");
                if (Directory.Exists(currentOwner)) Directory.Delete(currentOwner, recursive: true);
                MoveDirectory(backupOwner, currentOwner);
            }
            File.WriteAllBytes(Path.Combine(_installRoot, "bundle.json"), currentBundle);
            var componentPath = Path.Combine(_installRoot, "component-manifest.json");
            if (currentComponentManifest is null) File.Delete(componentPath);
            else File.WriteAllBytes(componentPath, currentComponentManifest);
            _ = await _startOwnerAndWaitAsync(CreateStartInfo(reconnect), reconnect, _ => { }, CancellationToken.None);
            var backend = await _readBackendEvidenceAsync(CancellationToken.None);
            if (!BackendMatches(backendBefore, backend)) return false;
            DeleteDirectory(work);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool BackendMatches(ComponentBackendEvidence before, ComponentBackendEvidence after) =>
        before.KeeperProcessId == after.KeeperProcessId
        && before.PublicSocket == after.PublicSocket && after.DispatchAllowed;

    internal static void ValidateDiskManifest(string candidateDirectory, ComponentUpdateManifest planned)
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

    private static string ComponentPrefix(ComponentKind kind) => kind switch
    {
        ComponentKind.App => "App/",
        ComponentKind.Owner => "Owner/",
        ComponentKind.Keeper => "Keeper/",
        _ => throw new InvalidDataException("Unknown component kind."),
    };

    private static bool IsComponentPath(string path) =>
        path.StartsWith("App/", StringComparison.Ordinal)
        || path.StartsWith("Owner/", StringComparison.Ordinal)
        || path.StartsWith("Keeper/", StringComparison.Ordinal);

    private static bool IsComponentManifest(string path) =>
        path.Equals("component-manifest.json", StringComparison.OrdinalIgnoreCase);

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

    private static void ValidateStagedOwner(string stagedOwner, IEnumerable<ComponentFile> expected)
    {
        var actual = Directory.EnumerateFiles(stagedOwner, "*", SearchOption.AllDirectories)
            .Select(path => new GenerationBundleFile(
                "Owner/" + Path.GetRelativePath(stagedOwner, path).Replace('\\', '/'),
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant()))
            .ToArray();
        if (!SameFiles(expected, actual)) throw new InvalidDataException("Staged Owner payload is incomplete or changed.");
    }

    private static string ReadReleaseId(string root)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "bundle.json")));
        return (document.RootElement.TryGetProperty("releaseId", out var camel)
                ? camel.GetString()
                : document.RootElement.GetProperty("ReleaseId").GetString())
            ?? throw new InvalidDataException("Bundle has no release identity.");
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
                System.Threading.Thread.Sleep(100);
            }
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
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
