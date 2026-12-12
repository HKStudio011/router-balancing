using System.IO.Compression;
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
            using (var archive = ZipFile.OpenRead(packagePath))
            {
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
            foreach (var file in failedManifest.Components
                         .Where(item => item.Kind == component)
                         .SelectMany(item => item.Files))
            {
                var stale = GenerationBundleManifestLoader.SafePayloadPath(root, file.Path);
                if (File.Exists(stale)) File.Delete(stale);
            }
            foreach (var directory in Directory.EnumerateDirectories(componentRoot, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(root, Path.GetRelativePath(componentRoot, directory)));
            foreach (var file in Directory.EnumerateFiles(componentRoot, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(root, Path.GetRelativePath(componentRoot, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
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
