using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.Core.Update;

namespace RouterBalancing.Updater;

/// <summary>Phối hợp combined update theo mixed-payload states, backend trước và App cuối.</summary>
public sealed class CombinedUpdateExecutor
{
    private static readonly JsonSerializerOptions BundleJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly string _installRoot;
    private readonly OwnerUpdateExecutor _ownerExecutor;
    private readonly ComponentUpdateExecutor _appExecutor;
    private readonly Func<ComponentUpdateManifest, PrepareHandoffRequest, CancellationToken, Task> _prepareKeeperAsync;
    private readonly Func<Task> _waitForKeeperAsync;
    private readonly Func<PrepareHandoffRequest, Task> _finalizeLaunchAsync;
    private readonly UpdateProgressReporter _progress;

    /// <summary>Lỗi combined gốc; không chứa reconnect capability hoặc secret.</summary>
    public Exception? LastError { get; private set; }

    /// <summary>Tạo coordinator; Keeper handoff được inject để Updater không phụ thuộc Owner host.</summary>
    public CombinedUpdateExecutor(string installRoot, OwnerUpdateExecutor ownerExecutor,
        ComponentUpdateExecutor appExecutor,
        Func<ComponentUpdateManifest, PrepareHandoffRequest, CancellationToken, Task> prepareKeeperAsync,
        Func<Task> waitForKeeperAsync, Func<PrepareHandoffRequest, Task> finalizeLaunchAsync,
        UpdateProgressReporter? progress = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        _installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
        _ownerExecutor = ownerExecutor ?? throw new ArgumentNullException(nameof(ownerExecutor));
        _appExecutor = appExecutor ?? throw new ArgumentNullException(nameof(appExecutor));
        _prepareKeeperAsync = prepareKeeperAsync ?? throw new ArgumentNullException(nameof(prepareKeeperAsync));
        _waitForKeeperAsync = waitForKeeperAsync ?? throw new ArgumentNullException(nameof(waitForKeeperAsync));
        _finalizeLaunchAsync = finalizeLaunchAsync ?? throw new ArgumentNullException(nameof(finalizeLaunchAsync));
        _progress = progress ?? (Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY")
            is { Length: > 0 } runtime
            ? new UpdateProgressReporter(Path.Combine(runtime, "update-progress.jsonl"))
            : new UpdateProgressReporter());
    }

    /// <summary>Commit từng mixed state; sau backend commit, lỗi bước sau là RecoveryRequired.</summary>
    public async Task<ComponentUpdateOutcome> ExecuteCombinedAsync(ComponentUpdateManifest manifest,
        string candidateRoot, PrepareHandoffRequest keeperRequest, ComponentProcessIdentity owner,
        ComponentProcessIdentity app, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrEmpty(candidateRoot);
        ArgumentNullException.ThrowIfNull(keeperRequest);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(app);
        _progress.Report("ComponentUpdate", new { component = "Combined" });
        var candidateDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidateRoot));
        var actions = ComponentUpdatePlanner.Build(manifest).Actions;
        if (actions.Count < 2 && (actions.Count != 1 || actions[0].Component != ComponentKind.Keeper))
            throw new InvalidDataException("Executor only accepts a Keeper-only or combined plan.");
        foreach (var kind in Enum.GetValues<ComponentKind>())
        {
            if (manifest.Components.Count(component => component.Kind == kind) != 1)
                throw new InvalidDataException("Every component must have exactly one manifest entry.");
        }
        if (PathsEqual(candidateDirectory, _installRoot))
            throw new InvalidDataException("Combined candidate must be outside the current install root.");
        var candidate = GenerationBundleManifestLoader.LoadAndValidate(
            candidateDirectory, manifest.ReleaseId, "win-x64");
        var current = GenerationBundleManifestLoader.LoadAndValidate(
            _installRoot, ReadReleaseId(_installRoot), "win-x64");
        OwnerUpdateExecutor.ValidateDiskManifest(candidateDirectory, manifest);
        ValidateCandidate(manifest, candidate, current);
        var candidateBundleBytes = File.ReadAllBytes(Path.Combine(candidateDirectory, "bundle.json"));
        var candidateComponentBytes = File.ReadAllBytes(Path.Combine(candidateDirectory, "component-manifest.json"));
        var hasKeeper = actions.Any(action => action.Component == ComponentKind.Keeper);
        var hasOwner = actions.Any(action => action.Component == ComponentKind.Owner);
        var hasApp = actions.Any(action => action.Component == ComponentKind.App);
        if (keeperRequest.ReleaseId != manifest.ReleaseId
            || !PathsEqual(keeperRequest.FinalDirectory, candidateDirectory))
        {
            throw new InvalidDataException("Combined launch request must use the final candidate directory.");
        }

        var parent = Directory.GetParent(_installRoot)?.FullName
            ?? throw new InvalidDataException("Install root has no parent for combined staging.");
        var work = Path.Combine(parent, ".rb-combined-update-" + Guid.NewGuid().ToString("N"));
        var backendCommitted = false;
        var outcome = ComponentUpdateOutcome.Committed;
        try
        {
            if (hasKeeper)
            {
                await _prepareKeeperAsync(manifest, keeperRequest, cancellationToken);
                // Sau khi launch được chấp nhận, activation có thể đã commit dù wait/finalizer fail.
                backendCommitted = true;
                await _waitForKeeperAsync();
            }
            if (hasOwner)
            {
                var ownerStep = CreateOwnerStep(manifest, candidateDirectory, candidate, current, work);
                var ownerOutcome = await _ownerExecutor.ExecuteOwnerOnlyAsync(ownerStep.Manifest,
                    ownerStep.Root, owner, cancellationToken);
                if (ownerOutcome != ComponentUpdateOutcome.Committed)
                {
                    outcome = backendCommitted ? ComponentUpdateOutcome.RecoveryRequired : ownerOutcome;
                }
                else
                {
                    backendCommitted = true;
                }
            }
            if (outcome == ComponentUpdateOutcome.Committed && hasKeeper)
                ApplyCommittedKeeper(manifest, candidateDirectory, candidate, work, candidateComponentBytes);
            if (outcome == ComponentUpdateOutcome.Committed && hasApp)
            {
                var appOutcome = await _appExecutor.ExecuteCombinedAppAsync(manifest,
                    candidateDirectory, app, cancellationToken);
                if (appOutcome != ComponentUpdateOutcome.Committed)
                    outcome = ComponentUpdateOutcome.RecoveryRequired;
            }
            if (outcome == ComponentUpdateOutcome.Committed)
            {
                File.WriteAllBytes(Path.Combine(_installRoot, "bundle.json"), candidateBundleBytes);
                File.WriteAllBytes(Path.Combine(_installRoot, "component-manifest.json"), candidateComponentBytes);
                GenerationBundleManifestLoader.LoadAndValidate(_installRoot, manifest.ReleaseId, "win-x64");
                await _finalizeLaunchAsync(keeperRequest);
                // Combined luôn có backend stage; không bao giờ commit App như action đầu tiên.
                backendCommitted = true;
                _progress.Report("Readiness", new { component = "Combined" });
            }
        }
        catch (Exception ex)
        {
            LastError = ex;
            _progress.Report("Rollback", new { component = "Combined" });
            // RecoveryRequired phải giữ work/backup cho recovery; không dọn evidence duy nhất.
            if (backendCommitted) return ComponentUpdateOutcome.RecoveryRequired;
            if (!Cleanup(work, out var earlyCleanupError))
            {
                LastError = new AggregateException(ex, earlyCleanupError!);
                return ComponentUpdateOutcome.RecoveryRequired;
            }
            throw;
        }

        if (outcome == ComponentUpdateOutcome.RecoveryRequired) return outcome;
        if (!Cleanup(work, out var cleanupError))
        {
            LastError = cleanupError;
            return ComponentUpdateOutcome.RecoveryRequired;
        }
        return outcome;
    }

    private IntermediatePackage CreateOwnerStep(ComponentUpdateManifest manifest, string candidateDirectory,
        GenerationBundleManifest candidate, GenerationBundleManifest current, string work)
    {
        var root = Path.Combine(work, "Owner-step");
        CopyDirectory(_installRoot, root);
        Directory.Delete(Path.Combine(root, "Owner"), recursive: true);
        CopyDirectory(Path.Combine(candidateDirectory, "Owner"), Path.Combine(root, "Owner"));
        var currentRelease = ReadReleaseId(_installRoot);
        var projected = new ComponentUpdateManifest
        {
            ReleaseId = manifest.ReleaseId,
            ProtocolMajor = manifest.ProtocolMajor,
            ProtocolMinorMinimum = manifest.ProtocolMinorMinimum,
            ProtocolMinorMaximum = manifest.ProtocolMinorMaximum,
        };
        foreach (var kind in Enum.GetValues<ComponentKind>())
        {
            var changed = kind == ComponentKind.Owner;
            var files = changed
                ? manifest.Components.Single(component => component.Kind == kind).Files
                : current.Files.Where(file => file.Path.StartsWith(ComponentPrefix(kind), StringComparison.Ordinal))
                    .Select(file => new ComponentFile(file.Path, file.Sha256)).ToList();
            var version = changed
                ? manifest.Components.Single(component => component.Kind == kind).Version
                : currentRelease;
            projected.Components.Add(new ComponentPayload(kind, changed, version, files));
        }
        WriteJson(Path.Combine(root, "component-manifest.json"), projected);
        WriteBundle(root, candidate);
        GenerationBundleManifestLoader.LoadAndValidate(root, manifest.ReleaseId, "win-x64");
        return new IntermediatePackage(root, projected);
    }

    private void ApplyCommittedKeeper(ComponentUpdateManifest manifest, string candidateDirectory,
        GenerationBundleManifest candidate, string work, byte[] candidateComponentBytes)
    {
        var staged = Path.Combine(work, "Keeper-new");
        var backup = Path.Combine(work, "Keeper-old");
        var currentKeeper = Path.Combine(_installRoot, "Keeper");
        var bundlePath = Path.Combine(_installRoot, "bundle.json");
        var componentPath = Path.Combine(_installRoot, "component-manifest.json");
        var previousBundle = File.ReadAllBytes(bundlePath);
        var previousComponent = File.ReadAllBytes(componentPath);
        var backupCreated = false;
        try
        {
            CopyDirectory(Path.Combine(candidateDirectory, "Keeper"), staged);
            ValidateStagedKeeper(staged, manifest.Components.Single(component =>
                component.Kind == ComponentKind.Keeper).Files);
            if (!File.ReadAllBytes(Path.Combine(candidateDirectory, "component-manifest.json"))
                    .AsSpan().SequenceEqual(candidateComponentBytes))
            {
                throw new InvalidDataException("Candidate component manifest changed during combined update.");
            }
            MoveDirectory(currentKeeper, backup);
            backupCreated = true;
            MoveDirectory(staged, currentKeeper);
            File.WriteAllBytes(componentPath, candidateComponentBytes);
            WriteBundle(_installRoot, candidate);
            GenerationBundleManifestLoader.LoadAndValidate(_installRoot, candidate.ReleaseId, "win-x64");
        }
        catch (Exception ex)
        {
            try
            {
                if (backupCreated)
                {
                    if (Directory.Exists(currentKeeper)) Directory.Delete(currentKeeper, recursive: true);
                    MoveDirectory(backup, currentKeeper);
                }
                File.WriteAllBytes(bundlePath, previousBundle);
                File.WriteAllBytes(componentPath, previousComponent);
                GenerationBundleManifestLoader.LoadAndValidate(_installRoot, ReadReleaseId(_installRoot), "win-x64");
            }
            catch (Exception restoreException)
            {
                throw new AggregateException(ex, restoreException);
            }
            throw;
        }
    }

    private static void ValidateStagedKeeper(string stagedKeeper, IEnumerable<ComponentFile> expected)
    {
        var actual = Directory.EnumerateFiles(stagedKeeper, "*", SearchOption.AllDirectories)
            .Select(path => new GenerationBundleFile(
                "Keeper/" + Path.GetRelativePath(stagedKeeper, path).Replace('\\', '/'),
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant()))
            .ToArray();
        if (!SameFiles(expected, actual))
            throw new InvalidDataException("Staged Keeper payload is incomplete or changed.");
    }

    private static void ValidateCandidate(ComponentUpdateManifest manifest, GenerationBundleManifest candidate,
        GenerationBundleManifest current)
    {
        var candidateStable = candidate.Files.Where(file => !IsComponentPath(file.Path)
            && !IsComponentManifest(file.Path)).ToArray();
        var currentStable = current.Files.Where(file => !IsComponentPath(file.Path)
            && !IsComponentManifest(file.Path)).ToArray();
        if (!SameFiles(currentStable, candidateStable))
            throw new InvalidDataException("Combined candidate changes stable root payload.");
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
    }

    private static void WriteBundle(string root, GenerationBundleManifest template)
    {
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !path.Equals(Path.Combine(root, "bundle.json"), StringComparison.OrdinalIgnoreCase))
            .Select(path => new GenerationBundleFile(Path.GetRelativePath(root, path).Replace('\\', '/'),
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant()))
            .ToArray();
        WriteJson(Path.Combine(root, "bundle.json"), new GenerationBundleManifest
        {
            ReleaseId = template.ReleaseId,
            RuntimeIdentifier = template.RuntimeIdentifier,
            ProtocolMajor = template.ProtocolMajor,
            ProtocolMinorMinimum = template.ProtocolMinorMinimum,
            ProtocolMinorMaximum = template.ProtocolMinorMaximum,
            AppEntryPoint = template.AppEntryPoint,
            KeeperEntryPoint = template.KeeperEntryPoint,
            Files = files,
        });
    }

    private static void WriteJson(string path, object value) =>
        File.WriteAllText(path, JsonSerializer.Serialize(value, BundleJsonOptions));

    private static bool Cleanup(string work, out Exception? error)
    {
        try
        {
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex;
            return false;
        }
    }

    private static string ReadReleaseId(string root)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "bundle.json")));
        return (document.RootElement.TryGetProperty("releaseId", out var camel)
                ? camel.GetString()
                : document.RootElement.GetProperty("ReleaseId").GetString())
            ?? throw new InvalidDataException("Bundle has no release identity.");
    }

    private static string ComponentPrefix(ComponentKind kind) => kind switch
    {
        ComponentKind.App => "App/",
        ComponentKind.Owner => "Owner/",
        ComponentKind.Keeper => "Keeper/",
        _ => throw new InvalidDataException("Unknown component kind."),
    };

    private static bool IsComponentPath(string path) =>
        path.StartsWith("App/", StringComparison.Ordinal) || path.StartsWith("Owner/", StringComparison.Ordinal)
        || path.StartsWith("Keeper/", StringComparison.Ordinal);

    private static bool IsComponentManifest(string path) =>
        path.Equals("component-manifest.json", StringComparison.OrdinalIgnoreCase);

    private static bool SameFiles(IEnumerable<ComponentFile> expected, IEnumerable<GenerationBundleFile> actual)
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

    private static bool SameFiles(IEnumerable<GenerationBundleFile> expected, IEnumerable<GenerationBundleFile> actual)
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

    private static bool PathsEqual(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);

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
                if (attempt >= 19) throw;
                Thread.Sleep(100);
            }
        }
    }

    private sealed record IntermediatePackage(string Root, ComponentUpdateManifest Manifest);
}
