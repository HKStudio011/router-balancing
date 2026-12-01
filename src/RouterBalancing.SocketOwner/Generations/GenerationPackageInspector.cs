using System.IO.Compression;
using System.Security.Cryptography;
using RouterBalancing.Contracts.Generations;

namespace RouterBalancing.SocketOwner.Generations;

/// <summary>Owner độc lập revalidate package signature, final path và payload trước launch.</summary>
public static class GenerationPackageInspector
{
    /// <summary>Production validation với pinned release key; caller không cung cấp trust root.</summary>
    public static GenerationBundleManifest ValidateTrusted(string finalDirectory, string generationsRoot,
        string expectedReleaseId, string packagePath, string signaturePath)
    {
#if DEBUG
        var publicKey = Environment.GetEnvironmentVariable("ROUTER_BALANCING_RELEASE_PUBLIC_KEY")
            is { Length: > 0 } overrideKey ? overrideKey : GenerationTrustedReleaseKey.PublicKeyBase64;
#else
        var publicKey = GenerationTrustedReleaseKey.PublicKeyBase64;
#endif
        return Validate(finalDirectory, generationsRoot, expectedReleaseId, packagePath, signaturePath, publicKey);
    }

    /// <summary>Validate final immutable path, ECDSA package signature và mọi file hash.</summary>
    public static GenerationBundleManifest Validate(string finalDirectory, string generationsRoot,
        string expectedReleaseId, string packagePath, string signaturePath, string publicKeyBase64)
    {
        GenerationBundleManifestLoader.ValidateReleaseId(expectedReleaseId);
        var root = Path.GetFullPath(generationsRoot);
        var expected = Path.GetFullPath(Path.Combine(root, expectedReleaseId));
        if (!string.Equals(Path.GetFullPath(finalDirectory), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Generation final path is outside the immutable layout.");
        _ = GenerationBundleManifestLoader.SafePayloadPath(root, expectedReleaseId);
        if (!File.Exists(packagePath) || !File.Exists(signaturePath))
            throw new InvalidDataException("Generation package or signature is missing.");
        try
        {
            var signature = Convert.FromBase64String(File.ReadAllText(signaturePath).Trim());
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64), out _);
            if (!key.VerifyHash(SHA256.HashData(File.ReadAllBytes(packagePath)), signature))
                throw new InvalidDataException("Generation package signature is invalid.");
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            throw new InvalidDataException("Generation package signature is invalid.", ex);
        }
        using (var archive = ZipFile.OpenRead(packagePath))
        {
            var manifestEntry = archive.GetEntry("bundle.json")
                ?? throw new InvalidDataException("Signed package has no generation manifest.");
            using var manifestStream = manifestEntry.Open();
            var signedHash = SHA256.HashData(manifestStream);
            var finalHash = SHA256.HashData(File.ReadAllBytes(Path.Combine(finalDirectory, "bundle.json")));
            if (!CryptographicOperations.FixedTimeEquals(signedHash, finalHash))
                throw new InvalidDataException("Signed package and final generation are not the same bundle.");
        }
        return GenerationBundleManifestLoader.LoadAndValidate(finalDirectory, expectedReleaseId, "win-x64");
    }
}
