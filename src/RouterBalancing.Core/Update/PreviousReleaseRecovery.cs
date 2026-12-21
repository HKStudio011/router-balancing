using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Updates;

namespace RouterBalancing.Core.Update;

/// <summary>Tải previous release từ GitHub, verify và restore đúng component sau update failure.</summary>
public sealed class PreviousReleaseRecovery(
    HttpClient http, string publicKeyBase64, Func<Task<bool>> readinessProbe)
{
    private static readonly Regex ReleaseTagPattern = new(@"^v\d+\.\d+\.\d+$", RegexOptions.Compiled);
    private static readonly string[] CleanupDirectories =
        ["App", "Owner", "Keeper", "Generations", "LegacyMigration", "LegacyBackup"];
    private static readonly string[] WebViewRuntimePaths =
        ["App/router-balancing.exe.WebView2", "router-balancing.exe.WebView2"];
    private const string FlatQuarantineRootRecord = "__quarantine-root.txt";

    /// <summary>Restore component từ previous-tag và chỉ trả RolledBack khi readiness probe xác nhận.</summary>
    public async Task<ComponentUpdateOutcome> RestoreAsync(string previousTag, ComponentKind component,
        string installRoot, ComponentUpdateManifest failedManifest, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(previousTag);
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        ArgumentNullException.ThrowIfNull(failedManifest);
        if (!ReleaseTagPattern.IsMatch(previousTag)) return ComponentUpdateOutcome.RecoveryRequired;
        var staging = Directory.CreateTempSubdirectory("rb-previous-recovery-");
        try
        {
            var assetName = $"router-balancing-{previousTag}-win.zip";
            var packagePath = Path.Combine(staging.FullName, assetName);
            var signaturePath = packagePath + ".sig";
            if (!await DownloadAsync(previousTag, assetName, packagePath, signaturePath, cancellationToken)
                || !PackageSignatureVerifier.Verify(packagePath, signaturePath, publicKeyBase64))
            {
                return ComponentUpdateOutcome.RecoveryRequired;
            }

            var componentRoot = Path.Combine(staging.FullName, "payload");
            var componentPrefix = ComponentPrefix(component);
            var extracted = 0;
            string? previousBundle = null;
            string? previousComponentManifest = null;
            using (var archive = ZipFile.OpenRead(packagePath))
            {
                previousBundle = ReadText(archive.GetEntry("bundle.json"));
                previousComponentManifest = ReadText(archive.GetEntry("component-manifest.json"));
                if (!ReleaseMetadataMatches(previousTag, previousBundle, previousComponentManifest))
                    return ComponentUpdateOutcome.RecoveryRequired;
                foreach (var entry in archive.Entries)
                {
                    // Directory entry không phải payload file; đưa vào SafePayloadPath/
                    // ExtractToFile sẽ làm cả rollback trả RecoveryRequired dù ZIP hợp lệ.
                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                    if (!entry.FullName.StartsWith(componentPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var attributes = unchecked((uint)entry.ExternalAttributes);
                    if ((attributes & 0xF0000000) == 0xA0000000)
                        return ComponentUpdateOutcome.RecoveryRequired;
                    var destination = GenerationBundleManifestLoader.SafePayloadPath(componentRoot, entry.FullName);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, overwrite: true);
                    extracted++;
                }
            }
            if (extracted == 0) return ComponentUpdateOutcome.RecoveryRequired;

            var root = Path.GetFullPath(installRoot);
            if (failedManifest.Components.Where(item => item.Kind == component)
                .SelectMany(item => item.Files)
                .Any(file => !file.Path.StartsWith(componentPrefix, StringComparison.OrdinalIgnoreCase)))
            {
                return ComponentUpdateOutcome.RecoveryRequired;
            }
            var restoreFiles = GetStagedPayloadFiles(componentRoot, root);
            var bundlePath = GenerationBundleManifestLoader.SafePayloadPath(root, "bundle.json");
            var componentManifestPath = GenerationBundleManifestLoader.SafePayloadPath(
                root, "component-manifest.json");
            var stalePaths = failedManifest.Components.Where(item => item.Kind == component)
                .SelectMany(item => item.Files)
                .Select(file => GenerationBundleManifestLoader.SafePayloadPath(root, file.Path)).ToArray();
            foreach (var stale in stalePaths)
            {
                if (File.Exists(stale)) File.Delete(stale);
            }
            CopyStagedPayload(restoreFiles);
            if (previousBundle is not null)
                File.WriteAllText(bundlePath, previousBundle);
            if (previousComponentManifest is not null)
                File.WriteAllText(componentManifestPath, previousComponentManifest);
            else if (File.Exists(componentManifestPath))
                File.Delete(componentManifestPath);
            return await readinessProbe() ? ComponentUpdateOutcome.RolledBack : ComponentUpdateOutcome.RecoveryRequired;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ComponentUpdateOutcome.RecoveryRequired;
        }
        finally
        {
            try { staging.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Temp không được dùng làm rollback source nên không cần giữ lại; System temp dọn phần còn lại.
            }
        }
    }

    /// <summary>Restore flat legacy package đã verify; chỉ readiness của previous App quyết định RolledBack.</summary>
    public async Task<ComponentUpdateOutcome> RestoreLegacyAsync(string previousTag, string installRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(previousTag);
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        if (!ReleaseTagPattern.IsMatch(previousTag)) return ComponentUpdateOutcome.RecoveryRequired;
        var staging = Directory.CreateTempSubdirectory("rb-previous-legacy-");
        try
        {
            var assetName = $"router-balancing-{previousTag}-win.zip";
            var packagePath = Path.Combine(staging.FullName, assetName);
            var signaturePath = packagePath + ".sig";
            if (!await DownloadAsync(previousTag, assetName, packagePath, signaturePath, cancellationToken)
                || !PackageSignatureVerifier.Verify(packagePath, signaturePath, publicKeyBase64))
            {
                return ComponentUpdateOutcome.RecoveryRequired;
            }

            var root = Path.GetFullPath(installRoot);
            var failedPaths = ReadFailedPayloadPaths(root);
            var payload = Path.Combine(staging.FullName, "payload");
            var hasBundle = false;
            var hasComponentManifest = false;
            using (var archive = ZipFile.OpenRead(packagePath))
            {
                if (archive.GetEntry("router-balancing.exe") is null)
                    return ComponentUpdateOutcome.RecoveryRequired;
                hasBundle = archive.GetEntry("bundle.json") is not null;
                hasComponentManifest = archive.GetEntry("component-manifest.json") is not null;
                foreach (var entry in archive.Entries)
                {
                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                    var attributes = unchecked((uint)entry.ExternalAttributes);
                    if ((attributes & 0xF0000000) == 0xA0000000)
                        return ComponentUpdateOutcome.RecoveryRequired;
                    var destination = GenerationBundleManifestLoader.SafePayloadPath(payload, entry.FullName);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, overwrite: true);
                }
            }

            var restoreFiles = GetStagedPayloadFiles(payload, root);
            var bundlePath = GenerationBundleManifestLoader.SafePayloadPath(root, "bundle.json");
            var componentManifestPath = GenerationBundleManifestLoader.SafePayloadPath(
                root, "component-manifest.json");
            CopyStagedPayload(restoreFiles);
            if (!await readinessProbe()) return ComponentUpdateOutcome.RecoveryRequired;
            var cleanup = PrepareFailedPayloadCleanup(payload, root, failedPaths);
            DeleteFailedPayload(cleanup, bundlePath, componentManifestPath);
            if (!hasBundle) File.Delete(bundlePath);
            if (!hasComponentManifest) File.Delete(componentManifestPath);
            return ComponentUpdateOutcome.RolledBack;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ComponentUpdateOutcome.RecoveryRequired;
        }
        finally
        {
            try { staging.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Temp không được dùng làm rollback source nên không cần giữ lại; System temp dọn phần còn lại.
            }
        }
    }

    /// <summary>Phát hiện file ngoài signed bundle mà không thay đổi disk.</summary>
    public static bool HasUnlistedFiles(string installRoot)
    {
        var root = Path.GetFullPath(installRoot);
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "bundle.json")));
        if (!document.RootElement.TryGetProperty("files", out _)
            && !document.RootElement.TryGetProperty("Files", out _))
            return false;
        var allowed = ReadManifestPaths(root);
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Any(file =>
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            return !relative.Equals("bundle.json", StringComparison.OrdinalIgnoreCase)
                && !GenerationBundleManifestLoader.IsPersistentData(relative)
                && !allowed.Contains(relative);
        });
    }

    /// <summary>Đưa quarantine ra ngoài payload nhưng giữ cùng volume để Directory.Move không hỏng giữa các ổ.</summary>
    public static string ResolveQuarantineDirectory(string payloadRoot, string quarantineName)
    {
        ArgumentException.ThrowIfNullOrEmpty(quarantineName);
        if (quarantineName is "." or ".."
            || quarantineName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || quarantineName.Contains('/') || quarantineName.Contains('\\'))
            throw new ArgumentException("Quarantine name must be a single file-name segment.", nameof(quarantineName));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(payloadRoot));
        var parent = Directory.GetParent(root)?.FullName
            ?? throw new InvalidDataException("Payload root has no parent for quarantine.");
        return Path.Combine(parent, $".{new DirectoryInfo(root).Name}.{quarantineName}");
    }

    /// <summary>Quarantine WebView2 runtime cache cũ ngoài signed payload và có thể restore khi cần.</summary>
    public static bool QuarantineWebViewRuntime(string payloadRoot, string quarantineDirectory)
    {
        var root = Path.GetFullPath(payloadRoot);
        var sources = WebViewRuntimePaths
            .Select(relative => GenerationBundleManifestLoader.SafePayloadPath(root, relative))
            .Where(Directory.Exists).ToArray();
        if (sources.Length == 0) return false;
        _ = Path.GetDirectoryName(quarantineDirectory)
            ?? throw new InvalidDataException("WebView2 quarantine has no parent.");
        if (Directory.Exists(quarantineDirectory))
        {
            if (Directory.EnumerateFileSystemEntries(quarantineDirectory).Any())
                throw new InvalidDataException("WebView2 quarantine must not already exist.");
            Directory.Delete(quarantineDirectory);
        }
        var moved = false;
        try
        {
            Directory.CreateDirectory(quarantineDirectory);
            File.WriteAllText(Path.Combine(quarantineDirectory, "payload-root.txt"), root);
            foreach (var source in sources)
            {
                var relative = Path.GetRelativePath(root, source);
                var destination = GenerationBundleManifestLoader.SafePayloadPath(quarantineDirectory, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                Directory.Move(source, destination);
                moved = true;
            }
            return true;
        }
        catch
        {
            if (moved) RestoreWebViewRuntime(root, quarantineDirectory);
            else if (Directory.Exists(quarantineDirectory)) Directory.Delete(quarantineDirectory, recursive: true);
            throw;
        }
    }

    /// <summary>Đưa WebView2 quarantine về payload khi readiness/recovery thất bại.</summary>
    public static void RestoreWebViewRuntime(string payloadRoot, string quarantineDirectory)
    {
        if (!Directory.Exists(quarantineDirectory)) return;
        var destinationRoot = payloadRoot;
        var rootRecord = Path.Combine(quarantineDirectory, "payload-root.txt");
        if (File.Exists(rootRecord))
        {
            var recorded = File.ReadAllText(rootRecord).Trim();
            if (string.IsNullOrWhiteSpace(recorded))
                throw new InvalidDataException("WebView2 quarantine payload root is invalid.");
            destinationRoot = Path.GetFullPath(recorded);
        }
        var restores = WebViewRuntimePaths
            .Select(relative => new
            {
                Source = GenerationBundleManifestLoader.SafePayloadPath(quarantineDirectory, relative),
                Destination = GenerationBundleManifestLoader.SafePayloadPath(destinationRoot, relative),
            })
            .Where(item => Directory.Exists(item.Source)).ToArray();
        if (restores.Any(item => Directory.Exists(item.Destination)))
            throw new InvalidDataException("WebView2 restore destination already exists.");
        foreach (var item in restores)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
            Directory.Move(item.Source, item.Destination);
        }
        Directory.Delete(quarantineDirectory, recursive: true);
    }

    /// <summary>Quarantine chỉ file thuộc previous ZIP nhưng không còn trong candidate bundle.</summary>
    public async Task QuarantinePreviousFlatFilesAsync(string previousTag, string installRoot,
        string quarantineDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(previousTag);
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        ArgumentException.ThrowIfNullOrEmpty(quarantineDirectory);
        if (!ReleaseTagPattern.IsMatch(previousTag)) throw new InvalidDataException("Previous release identity is invalid.");
        var root = Path.GetFullPath(installRoot);
        var quarantine = Path.GetFullPath(quarantineDirectory);
        if (Directory.Exists(quarantine))
            throw new InvalidDataException("Previous flat-payload quarantine must be empty or restored first.");
        var staging = Directory.CreateTempSubdirectory("rb-previous-flat-quarantine-");
        try
        {
            var assetName = $"router-balancing-{previousTag}-win.zip";
            var packagePath = Path.Combine(staging.FullName, assetName);
            var signaturePath = packagePath + ".sig";
            if (!await DownloadAsync(previousTag, assetName, packagePath, signaturePath, cancellationToken)
                || !PackageSignatureVerifier.Verify(packagePath, signaturePath, publicKeyBase64))
            {
                throw new InvalidDataException("Previous flat package could not be downloaded and verified.");
            }
            var allowed = ReadManifestPaths(root);
            Directory.CreateDirectory(quarantine);
            File.WriteAllText(Path.Combine(quarantine, FlatQuarantineRootRecord), root);
            var movedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var archive = ZipFile.OpenRead(packagePath);
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.EndsWith("/", StringComparison.Ordinal)
                    || allowed.Contains(entry.FullName)) continue;
                var source = GenerationBundleManifestLoader.SafePayloadPath(root, entry.FullName);
                if (!File.Exists(source)) continue;
                var destination = GenerationBundleManifestLoader.SafePayloadPath(quarantine, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(source, destination);
                for (var directory = Directory.GetParent(source); directory is not null;
                     directory = Directory.GetParent(directory.FullName))
                {
                    if (!directory.FullName.StartsWith(root + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase)) break;
                    movedDirectories.Add(directory.FullName);
                }
            }
            // Cosmetic cleanup: lỗi transient của delete thư mục rỗng (AV lock, race xóa)
            // không được undo các move quarantine đã thành công (OCR T040).
            try
            {
                foreach (var directory in movedDirectories.OrderByDescending(path => path.Length))
                {
                    if (!Directory.Exists(directory)
                        || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0
                        || Directory.EnumerateFileSystemEntries(directory).Any()) continue;
                    Directory.Delete(directory);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort: thư mục trống còn sót không ảnh hưởng correctness của quarantine.
            }
        }
        catch
        {
            if (Directory.Exists(quarantine)) RestorePreviousFlatFiles(root, quarantine);
            throw;
        }
        finally
        {
            try { staging.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Đưa toàn bộ file trong quarantine về đúng relative path trước rollback.</summary>
    public static void RestorePreviousFlatFiles(string installRoot, string quarantineDirectory)
    {
        if (!Directory.Exists(quarantineDirectory)) return;
        var callerRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
        var root = callerRoot;
        var rootRecord = Path.Combine(quarantineDirectory, FlatQuarantineRootRecord);
        if (File.Exists(rootRecord))
        {
            var recorded = File.ReadAllText(rootRecord).Trim();
            if (string.IsNullOrWhiteSpace(recorded))
            {
                if (Directory.EnumerateFiles(quarantineDirectory, "*", SearchOption.AllDirectories).Any(file =>
                        !Path.GetRelativePath(quarantineDirectory, file)
                            .Replace('\\', '/')
                            .Equals(FlatQuarantineRootRecord, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Flat-payload quarantine root is invalid.");
                Directory.Delete(quarantineDirectory, recursive: true);
                return;
            }
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(recorded));
            var rootPrefix = callerRoot + Path.DirectorySeparatorChar;
            if (!string.Equals(root, callerRoot, StringComparison.OrdinalIgnoreCase))
            {
                if (!root.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Flat-payload quarantine root is outside the install root.");
                _ = GenerationBundleManifestLoader.SafePayloadPath(callerRoot,
                    Path.GetRelativePath(callerRoot, root).Replace('\\', '/'));
            }
        }
        foreach (var file in Directory.EnumerateFiles(quarantineDirectory, "*", SearchOption.AllDirectories)
                     .OrderBy(path => path.Length))
        {
            var relative = Path.GetRelativePath(quarantineDirectory, file).Replace('\\', '/');
            if (relative.Equals(FlatQuarantineRootRecord, StringComparison.OrdinalIgnoreCase)) continue;
            var destination = GenerationBundleManifestLoader.SafePayloadPath(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Move(file, destination, overwrite: true);
        }
        Directory.Delete(quarantineDirectory, recursive: true);
    }

    private static HashSet<string> ReadManifestPaths(string installRoot)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(installRoot, "bundle.json")));
        var files = document.RootElement.TryGetProperty("files", out var camel)
            ? camel
            : document.RootElement.GetProperty("Files");
        return files.EnumerateArray().Select(entry =>
        {
            var path = entry.TryGetProperty("path", out var camelPath)
                ? camelPath.GetString()
                : entry.GetProperty("Path").GetString();
            return path ?? throw new InvalidDataException("Bundle contains an empty file path.");
        }).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static HashSet<string> ReadFailedPayloadPaths(string installRoot)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "LegacyRecovery.ps1", "LegacyRecovery.cmd", "legacy-migration.json",
            "router-balancing-launcher.cmd", "start-current-generation.ps1",
            "bundle.json", "component-manifest.json",
        };
        foreach (var name in CleanupDirectories)
        {
            var directory = GenerationBundleManifestLoader.SafePayloadPath(installRoot, name);
            if (!Directory.Exists(directory)) continue;
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                paths.Add(Path.GetRelativePath(installRoot, file).Replace('\\', '/'));
        }
        AddManifestPaths(Path.Combine(installRoot, "bundle.json"), "files");
        AddManifestPaths(Path.Combine(installRoot, "component-manifest.json"), "components");
        return paths;

        void AddManifestPaths(string manifestPath, string collectionName)
        {
            if (!File.Exists(manifestPath)) return;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
                var root = document.RootElement;
                var camel = char.ToLowerInvariant(collectionName[0]) + collectionName[1..];
                var collection = root.TryGetProperty(camel, out var camelProperty) ? camelProperty
                    : root.GetProperty(collectionName);
                if (collectionName == "components")
                {
                    foreach (var component in collection.EnumerateArray()) AddFiles(component);
                }
                else
                {
                    AddFiles(root);
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                // Manifest lỗi đã là evidence; chỉ cleanup update-owned paths đã biết, không suy rộng scope.
            }
        }

        void AddFiles(JsonElement parent)
        {
            var files = parent.TryGetProperty("files", out var camelFiles) ? camelFiles
                : parent.GetProperty("Files");
            foreach (var file in files.EnumerateArray())
            {
                var path = file.TryGetProperty("path", out var camelPath) ? camelPath.GetString()
                    : file.GetProperty("Path").GetString();
                if (!string.IsNullOrWhiteSpace(path)) paths.Add(path);
            }
        }
    }

    private static FailedPayloadCleanup PrepareFailedPayloadCleanup(string payloadRoot, string installRoot,
        HashSet<string> failedPaths)
    {
        var expected = Directory.EnumerateFiles(payloadRoot, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(payloadRoot, path).Replace('\\', '/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = failedPaths.Where(path => !expected.Contains(path))
            .Select(path => GenerationBundleManifestLoader.SafePayloadPath(installRoot, path)).ToArray();
        var directories = CleanupDirectories.Where(name => Directory.Exists(Path.Combine(installRoot, name)))
            .Select(name => GenerationBundleManifestLoader.SafePayloadPath(installRoot, name)).ToArray();
        foreach (var file in files)
        {
            if (!File.Exists(file)) continue;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        return new FailedPayloadCleanup(files, directories);
    }

    private static void DeleteFailedPayload(FailedPayloadCleanup cleanup,
        string bundlePath, string componentManifestPath)
    {
        foreach (var file in cleanup.Files.Where(path =>
                     !string.Equals(path, bundlePath, StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(path, componentManifestPath, StringComparison.OrdinalIgnoreCase)))
        {
            File.Delete(file);
        }
        foreach (var directory in cleanup.Directories.OrderByDescending(path => path.Length))
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
    }

    private sealed record FailedPayloadCleanup(string[] Files, string[] Directories);

    private static StagedFile[] GetStagedPayloadFiles(string payloadRoot, string installRoot) =>
        Directory.EnumerateFiles(payloadRoot, "*", SearchOption.AllDirectories)
            .Select(file => new StagedFile(file,
                GenerationBundleManifestLoader.SafePayloadPath(installRoot,
                    Path.GetRelativePath(payloadRoot, file).Replace('\\', '/'))))
            .ToArray();

    private static void CopyStagedPayload(IReadOnlyList<StagedFile> files)
    {
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file.Destination)!);
            File.Copy(file.Source, file.Destination, overwrite: true);
        }
    }

    private sealed record StagedFile(string Source, string Destination);

    private static bool ReleaseMetadataMatches(string previousTag, string? bundle, string? componentManifest)
    {
        var expected = previousTag.TrimStart('v');
        try
        {
            if (bundle is not null)
            {
                using var document = JsonDocument.Parse(bundle);
                var releaseId = document.RootElement.TryGetProperty("releaseId", out var camel)
                    ? camel.GetString()
                    : document.RootElement.GetProperty("ReleaseId").GetString();
                if (!string.Equals(releaseId, expected, StringComparison.OrdinalIgnoreCase)) return false;
            }
            if (componentManifest is not null)
            {
                using var document = JsonDocument.Parse(componentManifest);
                var releaseId = document.RootElement.TryGetProperty("releaseId", out var camel)
                    ? camel.GetString()
                    : document.RootElement.GetProperty("ReleaseId").GetString();
                if (!string.Equals(releaseId, expected, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string? ReadText(ZipArchiveEntry? entry)
    {
        if (entry is null) return null;
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private async Task<bool> DownloadAsync(string previousTag, string assetName,
        string packagePath, string signaturePath, CancellationToken cancellationToken)
    {
        var baseUri = http.BaseAddress ?? new Uri("https://github.com/HKStudio011/router-balancing/releases/download/");
        var packageUri = new Uri(baseUri, $"{previousTag}/{assetName}");
        using var package = await http.GetAsync(packageUri, cancellationToken);
        if (!package.IsSuccessStatusCode) return false;
        await File.WriteAllBytesAsync(packagePath, await package.Content.ReadAsByteArrayAsync(cancellationToken),
            cancellationToken);
        using var signature = await http.GetAsync(new Uri(baseUri, $"{previousTag}/{assetName}.sig"), cancellationToken);
        if (!signature.IsSuccessStatusCode) return false;
        await File.WriteAllTextAsync(signaturePath,
            await signature.Content.ReadAsStringAsync(cancellationToken), cancellationToken);
        return true;
    }

    private static string ComponentPrefix(ComponentKind component) => component switch
    {
        ComponentKind.App => "App/",
        ComponentKind.Owner => "Owner/",
        ComponentKind.Keeper => "Keeper/",
        _ => throw new ArgumentOutOfRangeException(nameof(component)),
    };
}
