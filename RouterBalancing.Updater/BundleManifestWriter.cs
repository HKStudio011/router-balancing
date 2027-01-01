using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Generations;

namespace RouterBalancing.Updater;

/// <summary>Writer chuẩn cho bundle.json sau khi commit payload vào install disk.</summary>
internal static class BundleManifestWriter
{
    private static readonly JsonSerializerOptions BundleJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>
    /// Recompute bundle.json từ file thật trên disk, chỉ lấy identity (release/protocol/entrypoints)
    /// từ template. Root bootstrap thuộc install — pipeline rebuild nó mỗi release (SourceRevisionId
    /// + ký + Core embedded) nên hash root trong bundle candidate không bao giờ khớp install; bundle
    /// của install phải mô tả đúng disk của install. Persistent data (operator-backup, cache WebView2)
    /// bị loại vì sống ngoài signed manifest và đổi nội dung lúc runtime — nếu liệt kê, lần
    /// LoadAndValidate kế tiếp sẽ vỡ vì disk-scan cũng loại chúng khỏi so sánh.
    /// </summary>
    internal static void Write(string root, GenerationBundleManifest template)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentException.ThrowIfNullOrEmpty(root);
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.Equals("bundle.json", StringComparison.OrdinalIgnoreCase)
                && !GenerationBundleManifestLoader.IsPersistentData(path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => new GenerationBundleFile(path, Hash(Path.Combine(root, path))))
            .ToArray();
        File.WriteAllText(Path.Combine(root, "bundle.json"), JsonSerializer.Serialize(new GenerationBundleManifest
        {
            ReleaseId = template.ReleaseId,
            RuntimeIdentifier = template.RuntimeIdentifier,
            ProtocolMajor = template.ProtocolMajor,
            ProtocolMinorMinimum = template.ProtocolMinorMinimum,
            ProtocolMinorMaximum = template.ProtocolMinorMaximum,
            AppEntryPoint = template.AppEntryPoint,
            KeeperEntryPoint = template.KeeperEntryPoint,
            Files = files,
        }, BundleJsonOptions));
    }

    private static string Hash(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
}
