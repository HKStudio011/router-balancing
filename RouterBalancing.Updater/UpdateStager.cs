using System.IO.Compression;
using System.Text.Json;
using System.Security.Cryptography;
using RouterBalancing.Contracts.Generations;

namespace RouterBalancing.Updater;

/// <summary>
/// Các bước update an toàn: trích zip sang staging, chờ file đích hết lock,
/// chỉ sau đó mới ghi vào thư mục app — extract trực tiếp vào appDir dở dang
/// sẽ để lại folder lẫn lộn runtime self-contained + framework-dependent (gây
/// lỗi host ".NET missing" vì hostfxr self-contained cạnh exe làm apphost
/// chọn sai chỗ phân giải framework).
/// </summary>
internal static class UpdateStager
{
    /// <summary>Trích vào unique directory, chặn traversal/reparse-point trước khi ghi payload.</summary>
    internal static string ExtractToUniqueStaging(string zipPath, string stagingParent)
    {
        ArgumentException.ThrowIfNullOrEmpty(zipPath);
        ArgumentException.ThrowIfNullOrEmpty(stagingParent);
        var parent = Path.GetFullPath(stagingParent);
        Directory.CreateDirectory(parent);
        var staging = Path.Combine(parent, ".staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var entry in archive.Entries)
            {
                var attributes = unchecked((uint)entry.ExternalAttributes);
                if ((attributes & 0xF0000000) == 0xA0000000)
                    throw new InvalidDataException("Generation archive contains a symbolic link.");
                var entryPath = entry.FullName.TrimEnd('/', '\\');
                if (entryPath.Length == 0) continue;
                var destination = GenerationBundleManifestLoader.SafePayloadPath(staging, entryPath);
                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destination);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination, overwrite: false);
            }
            return staging;
        }
        catch
        {
            try { Directory.Delete(staging, recursive: true); } catch { }
            throw;
        }
    }

    /// <summary>Validate rồi atomic rename vào Generations/&lt;release-id&gt;; không overwrite release cũ.</summary>
    internal static string CommitGeneration(string stagingDirectory, string generationsRoot, string releaseId,
        string? packagePath = null)
    {
        GenerationBundleManifestLoader.ValidateReleaseId(releaseId);
        var staging = Path.GetFullPath(stagingDirectory);
        var root = Path.GetFullPath(generationsRoot);
        if (!string.Equals(Path.GetPathRoot(staging), Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Generation staging must be on the same volume.");
        var final = GenerationBundleManifestLoader.SafePayloadPath(root, releaseId);
        if (Directory.Exists(final) || File.Exists(final))
        {
            if (packagePath is not null && Directory.Exists(final) && SignedManifestMatches(packagePath, final))
            {
                // bundle.json khớp chỉ chứng minh signed metadata; executable/DLL trên disk vẫn phải
                // được revalidate trước khi retry coi existing generation là staged thành công.
                GenerationPackageValidator.Validate(final, releaseId, "win-x64");
                return final;
            }
            throw new InvalidDataException("Generation release already exists and is immutable.");
        }
        GenerationPackageValidator.Validate(staging, releaseId, "win-x64");
        Directory.CreateDirectory(root);
        Directory.Move(staging, final);
        return final;
    }

    private static bool SignedManifestMatches(string packagePath, string finalDirectory)
    {
        try
        {
            using var archive = ZipFile.OpenRead(packagePath);
            var entry = archive.GetEntry("bundle.json");
            if (entry is null) return false;
            using var stream = entry.Open();
            var signedHash = SHA256.HashData(stream);
            var finalHash = SHA256.HashData(File.ReadAllBytes(Path.Combine(finalDirectory, "bundle.json")));
            return CryptographicOperations.FixedTimeEquals(signedHash, finalHash);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return false;
        }
    }

    /// <summary>Trích vào unique staging directory để hai updater/test runs không xóa hoặc ghi đè lẫn nhau.</summary>
    internal static string ExtractToStaging(string zipPath) => ExtractToStaging(zipPath,
        Path.Combine(Path.GetTempPath(), "RouterBalancing_Update"));

    internal static string ExtractToStaging(string zipPath, string stagingParent)
    {
        var staging = Path.Combine(Path.GetFullPath(stagingParent),
            "staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            ZipFile.ExtractToDirectory(zipPath, staging, overwriteFiles: true);
            return staging;
        }
        catch
        {
            Directory.Delete(staging, recursive: true);
            throw;
        }
    }

    /// <summary>
    /// Zip phải là bản self-contained: runtimeconfig có <c>includedFrameworks</c>
    /// và <c>hostfxr.dll</c> cạnh exe. Zip framework-dependent ghi đè lên appDir sẽ
    /// chuyển cài đặt sang FDD giữa chừng — hostfxr self-contained cạnh exe lẫn lộn
    /// với phân giải framework hệ thống → lỗi ".NET missing"/hostfxr ở máy không
    /// cài runtime (bug đã từng xảy ra — xem comment class).
    /// </summary>
    internal static bool VerifySelfContained(string stagingDir)
    {
        var runtimeConfigPath = Path.Combine(stagingDir, "router-balancing.runtimeconfig.json");
        if (!File.Exists(runtimeConfigPath) || !File.Exists(Path.Combine(stagingDir, "hostfxr.dll")))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(runtimeConfigPath));
            return doc.RootElement.TryGetProperty("runtimeOptions", out var runtimeOptions)
                && runtimeOptions.TryGetProperty("includedFrameworks", out var frameworks)
                && frameworks.ValueKind == JsonValueKind.Array
                && frameworks.GetArrayLength() > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Chờ mọi file trong staging đã tồn tại ở <paramref name="appDir"/> mở ghi
    /// exclusive được (hết lock) trong <paramref name="timeout"/>. Mỗi pass thu
    /// thập TOÀN BỘ file còn lock (không dừng ở file đầu) để chẩn đoán đủ.
    /// </summary>
    /// <returns>Danh sách file vẫn lock sau timeout (rỗng = tất cả writable).</returns>
    internal static IReadOnlyList<string> WaitUntilWritable(string stagingDir, string appDir, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (true)
        {
            var lockedFiles = new List<string>();
            foreach (var src in Directory.EnumerateFiles(stagingDir, "*", SearchOption.AllDirectories))
            {
                var dst = Path.Combine(appDir, Path.GetRelativePath(stagingDir, src));
                if (!File.Exists(dst)) continue;

                try
                {
                    // FileShare.None: file đang được process khác load/mở sẽ ném IOException
                    using var _ = File.Open(dst, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException)
                {
                    lockedFiles.Add(dst);
                }
            }

            if (lockedFiles.Count == 0) return [];
            if (DateTime.UtcNow >= deadline) return lockedFiles;

            Thread.Sleep(500);
        }
    }

    /// <summary>Copy toàn bộ file staging (kể cả thư mục con) vào appDir, ghi đè file trùng.</summary>
    internal static void CopyDirectory(string stagingDir, string appDir)
    {
        foreach (var dir in Directory.EnumerateDirectories(stagingDir, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(appDir, Path.GetRelativePath(stagingDir, dir)));
        }

        foreach (var src in Directory.EnumerateFiles(stagingDir, "*", SearchOption.AllDirectories))
        {
            var dst = Path.Combine(appDir, Path.GetRelativePath(stagingDir, src));
            File.Copy(src, dst, overwrite: true);
        }
    }
}
