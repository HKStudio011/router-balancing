using System.IO.Compression;
using RouterBalancing.Contracts.Generations;

namespace RouterBalancing.Core.Update;

/// <summary>Included updater đã được verify và staged từ package mới, không phải installed updater.</summary>
public sealed record PreparedPackageUpdater(string ExecutablePath, string WorkingDirectory, string StagingDirectory);

/// <summary>Verify signature trước extract, revalidate manifest/hash rồi chọn included updater.</summary>
public static class PackageUpdateSupervisor
{
    /// <summary>Staging độc lập theo run; mọi lỗi đều fail closed và dọn staging vừa tạo.</summary>
    public static PreparedPackageUpdater Prepare(string packagePath, string signaturePath, string releaseId,
        string stagingRoot, string? publicKeyBase64 = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(packagePath);
        ArgumentException.ThrowIfNullOrEmpty(signaturePath);
        ArgumentException.ThrowIfNullOrEmpty(releaseId);
        ArgumentException.ThrowIfNullOrEmpty(stagingRoot);
        if (!PackageSignatureVerifier.Verify(packagePath, signaturePath,
                publicKeyBase64 ?? PackageSignatureVerifier.ReleasePublicKeyBase64))
        {
            throw new InvalidDataException("Package signature is invalid.");
        }

        var root = Path.GetFullPath(stagingRoot);
        Directory.CreateDirectory(root);
        var staging = Path.Combine(root, "package-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            ExtractVerifiedPackage(packagePath, staging);
            _ = GenerationBundleManifestLoader.LoadAndValidate(staging, releaseId, "win-x64");
            var executable = GenerationBundleManifestLoader.SafePayloadPath(
                staging, "App/RouterBalancing.Updater.exe");
            if (!File.Exists(executable)) throw new InvalidDataException("Included package updater is missing.");
            return new PreparedPackageUpdater(executable, Path.GetDirectoryName(executable)!, staging);
        }
        catch
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            throw;
        }
    }

    private static void ExtractVerifiedPackage(string packagePath, string staging)
    {
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var archive = ZipFile.OpenRead(packagePath);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
            var attributes = unchecked((uint)entry.ExternalAttributes);
            if ((attributes & 0xF0000000) == 0xA0000000)
                throw new InvalidDataException("Package links are not allowed.");
            var destination = GenerationBundleManifestLoader.SafePayloadPath(staging, entry.FullName);
            if (!destinations.Add(destination))
                throw new InvalidDataException("Package contains duplicate payload paths.");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var source = entry.Open();
            using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            source.CopyTo(target);
        }
    }
}
