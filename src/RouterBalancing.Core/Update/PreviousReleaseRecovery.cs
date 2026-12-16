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

            var root = Path.GetFullPath(installRoot);
            var restoreFiles = GetStagedPayloadFiles(payload, root);
            var bundlePath = GenerationBundleManifestLoader.SafePayloadPath(root, "bundle.json");
            var componentManifestPath = GenerationBundleManifestLoader.SafePayloadPath(
                root, "component-manifest.json");
            CopyStagedPayload(restoreFiles);
            if (!hasBundle) File.Delete(bundlePath);
            if (!hasComponentManifest) File.Delete(componentManifestPath);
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
