using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Generations;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Prevalidate released backups rồi khôi phục và rehash mọi destination file.</summary>
public static class LegacyBackupRestorer
{
    /// <summary>Khôi phục entrypoint/runtime files từ `LegacyBackup/v1.12.4`.</summary>
    public static void Restore(string installRoot)
    {
        var backup = Path.Combine(installRoot, "LegacyBackup", "v1.12.4");
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(backup, "manifest.json")));
        if (document.RootElement.GetProperty("sourceVersion").GetString() != "1.12.4.0")
            throw new InvalidDataException("Legacy backup version is incompatible.");

        var files = new List<BackupFile>();
        foreach (var file in document.RootElement.GetProperty("files").EnumerateArray())
        {
            var relative = file.GetProperty("path").GetString()
                ?? throw new InvalidDataException("Legacy backup path is missing.");
            if (Path.GetFileName(relative) != relative)
                throw new InvalidDataException("Legacy backup only supports root entrypoint files.");
            var source = GenerationBundleManifestLoader.SafePayloadPath(backup, relative);
            var expected = file.GetProperty("sha256").GetString()
                ?? throw new InvalidDataException("Legacy backup hash is missing.");
            if (file.GetProperty("length").GetInt64() != new FileInfo(source).Length)
                throw new InvalidDataException("Legacy backup length does not match the manifest.");
            if (!HashMatches(source, expected))
                throw new InvalidDataException("Legacy backup hash does not match the manifest.");
            files.Add(new BackupFile(relative, expected, source));
        }
        if (files.Count == 0) throw new InvalidDataException("Legacy backup is empty.");

        foreach (var file in files)
        {
            var destination = GenerationBundleManifestLoader.SafePayloadPath(installRoot, file.RelativePath);
            File.Copy(file.SourcePath, destination, overwrite: true);
            if (!HashMatches(destination, file.ExpectedHash))
                throw new InvalidDataException("Restored legacy file failed hash verification.");
        }
    }

    private static bool HashMatches(string path, string expectedHash)
    {
        if (expectedHash.Length != 64 || !expectedHash.All(Uri.IsHexDigit)) return false;
        var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(actual),
            System.Text.Encoding.ASCII.GetBytes(expectedHash.ToUpperInvariant()));
    }

    private sealed record BackupFile(string RelativePath, string ExpectedHash, string SourcePath);
}
