using System.Security.Cryptography;
using System.Text.Json;

namespace RouterBalancing.Contracts.Generations;

/// <summary>Manifest immutable của một App/Keeper generation.</summary>
public sealed class GenerationBundleManifest
{
    public string ReleaseId { get; init; } = string.Empty;
    public string RuntimeIdentifier { get; init; } = string.Empty;
    public int ProtocolMajor { get; init; }
    public int ProtocolMinorMinimum { get; init; }
    public int ProtocolMinorMaximum { get; init; }
    public string AppEntryPoint { get; init; } = string.Empty;
    public string KeeperEntryPoint { get; init; } = string.Empty;
    public IReadOnlyList<GenerationBundleFile> Files { get; init; } = [];
}

/// <summary>Hash SHA-256 của một file payload, path luôn tương đối và dùng '/'.</summary>
public sealed record GenerationBundleFile(string Path, string Sha256);

/// <summary>Load/validate manifest và recompute hashes mà không tin caller.</summary>
public static class GenerationBundleManifestLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static GenerationBundleManifest LoadAndValidate(string directory, string expectedReleaseId,
        string expectedRuntimeIdentifier)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ValidateReleaseId(expectedReleaseId);
        var fullDirectory = Path.GetFullPath(directory);
        var manifestPath = Path.Combine(fullDirectory, "bundle.json");
        if (!File.Exists(manifestPath)) throw new InvalidDataException("Generation manifest is missing.");
        GenerationBundleManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<GenerationBundleManifest>(
                File.ReadAllText(manifestPath), JsonOptions) ?? throw new InvalidDataException("Generation manifest is invalid.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Generation manifest is invalid.", ex);
        }
        if (manifest.ReleaseId != expectedReleaseId || manifest.RuntimeIdentifier != expectedRuntimeIdentifier
            || manifest.ProtocolMajor != 1 || manifest.ProtocolMinorMinimum < 0
            || manifest.ProtocolMinorMaximum < manifest.ProtocolMinorMinimum
            || manifest.AppEntryPoint != "App/router-balancing.exe"
            || manifest.KeeperEntryPoint != "Keeper/RouterBalancing.Keeper.exe")
            throw new InvalidDataException("Generation manifest identity or protocol is incompatible.");
        if (manifest.Files.Count == 0) throw new InvalidDataException("Generation payload is empty.");

        var uniquePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            var relative = ValidateRelativePath(file.Path);
            if (!uniquePaths.Add(relative) || file.Sha256.Length != 64
                || !file.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("Generation file manifest is invalid.");
            var path = SafePayloadPath(fullDirectory, relative);
            if (!File.Exists(path)) throw new InvalidDataException("Generation payload file is missing.");
            var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            if (!CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(actual),
                System.Text.Encoding.ASCII.GetBytes(file.Sha256.ToUpperInvariant())))
                throw new InvalidDataException("Generation payload hash does not match the manifest.");
        }
        foreach (var required in new[]
        {
            manifest.AppEntryPoint, manifest.KeeperEntryPoint,
            "App/hostfxr.dll", "Keeper/hostfxr.dll",
            "App/router-balancing.runtimeconfig.json", "Keeper/RouterBalancing.Keeper.runtimeconfig.json",
        })
        {
            if (!File.Exists(SafePayloadPath(fullDirectory, required)))
                throw new InvalidDataException("Generation is not a complete self-contained App/Keeper bundle.");
        }
        if (!uniquePaths.Contains(manifest.AppEntryPoint) || !uniquePaths.Contains(manifest.KeeperEntryPoint))
            throw new InvalidDataException("Generation entrypoints must be covered by manifest hashes.");
        var diskFiles = Directory.EnumerateFiles(fullDirectory, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(fullDirectory, path).Replace('\\', '/'))
            .Where(path => !string.Equals(path, "bundle.json", StringComparison.OrdinalIgnoreCase)
                && !IsPersistentData(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        uniquePaths.RemoveWhere(IsPersistentData);
        if (!diskFiles.SetEquals(uniquePaths))
        {
            var unlisted = diskFiles.Except(uniquePaths, StringComparer.OrdinalIgnoreCase).Order().FirstOrDefault();
            if (unlisted is not null)
                throw new InvalidDataException($"Generation payload contains an unlisted file: {unlisted}");
            var missing = uniquePaths.Except(diskFiles, StringComparer.OrdinalIgnoreCase).Order().FirstOrDefault();
            throw new InvalidDataException($"Generation payload manifest is incomplete: {missing}");
        }
        return manifest;
    }

    public static string SafePayloadPath(string root, string relativePath)
    {
        var relative = ValidateRelativePath(relativePath);
        var fullRoot = Path.GetFullPath(root);
        var path = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Generation path escapes its root.");
        var current = new DirectoryInfo(fullRoot);
        if (current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Generation path contains a reparse point.");
        foreach (var segment in relative.Split('/'))
        {
            current = new DirectoryInfo(Path.Combine(current.FullName, segment));
            if (!current.Exists) break;
            if (current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Generation path contains a reparse point.");
        }
        if (File.Exists(path) && new FileInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Generation path contains a reparse point.");
        return path;
    }

    public static void ValidateReleaseId(string releaseId)
    {
        if (string.IsNullOrWhiteSpace(releaseId)
            || releaseId.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')))
            throw new InvalidDataException("Release identity is invalid.");
    }

    /// <summary>Runtime data được phép nằm ngoài signed manifest; mọi path khác vẫn phải khớp hash.</summary>
    public static bool IsPersistentData(string path) =>
        path.Equals("operator-backup/config.json", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("App/router-balancing.exe.WebView2/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("router-balancing.exe.WebView2/", StringComparison.OrdinalIgnoreCase);

    private static string ValidateRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("Generation relative path is invalid.");
        var normalized = path.Replace('\\', '/');
        if (Path.IsPathRooted(path) || normalized.StartsWith('/') || normalized.Contains(':')
            || normalized.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new InvalidDataException("Generation relative path is invalid.");
        return normalized;
    }
}
