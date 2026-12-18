using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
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

    /// <summary>Production validation cho verified staging có tên ngẫu nhiên, vẫn pin trust root.</summary>
    public static GenerationBundleManifest ValidateTrustedCandidate(string candidateDirectory,
        string expectedReleaseId, string packagePath, string signaturePath)
    {
#if DEBUG
        var publicKey = Environment.GetEnvironmentVariable("ROUTER_BALANCING_RELEASE_PUBLIC_KEY")
            is { Length: > 0 } overrideKey ? overrideKey : GenerationTrustedReleaseKey.PublicKeyBase64;
#else
        var publicKey = GenerationTrustedReleaseKey.PublicKeyBase64;
#endif
        return ValidateCandidate(candidateDirectory, expectedReleaseId, packagePath, signaturePath, publicKey);
    }

    /// <summary>Validate payload đã extract bằng manifest/hash; không yêu cầu giữ ZIP hoặc chữ ký bên trong install root.</summary>
    public static GenerationBundleManifest ValidateCurrentPayload(string payloadDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(payloadDirectory);
        var root = Path.GetFullPath(payloadDirectory);
        var manifestPath = GenerationBundleManifestLoader.SafePayloadPath(root, "bundle.json");
        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var releaseId = document.RootElement.TryGetProperty("releaseId", out var camel)
            ? camel.GetString()
            : document.RootElement.GetProperty("ReleaseId").GetString();
        if (string.IsNullOrWhiteSpace(releaseId)) throw new InvalidDataException("Current payload release is missing.");
        var manifest = GenerationBundleManifestLoader.LoadAndValidate(root, releaseId, "win-x64");
        foreach (var entryPoint in new[] { "router-balancing.exe", "Owner/RouterBalancing.SocketOwner.exe" })
        {
            if (!File.Exists(GenerationBundleManifestLoader.SafePayloadPath(root, entryPoint)))
                throw new InvalidDataException($"Current payload entry point is missing: {entryPoint}");
        }
        return manifest;
    }

    /// <summary>Validate verified staging path, ECDSA signature và đồng nhất bundle/payload.</summary>
    public static GenerationBundleManifest ValidateCandidate(string candidateDirectory, string expectedReleaseId,
        string packagePath, string signaturePath, string publicKeyBase64) =>
        ValidateCore(candidateDirectory, expectedReleaseId, packagePath, signaturePath, publicKeyBase64, null);

    /// <summary>Validate final immutable path, ECDSA package signature và mọi file hash.</summary>
    public static GenerationBundleManifest Validate(string finalDirectory, string generationsRoot,
        string expectedReleaseId, string packagePath, string signaturePath, string publicKeyBase64) =>
        ValidateCore(finalDirectory, expectedReleaseId, packagePath, signaturePath, publicKeyBase64, generationsRoot);

    private static GenerationBundleManifest ValidateCore(string finalDirectory, string expectedReleaseId,
        string packagePath, string signaturePath, string publicKeyBase64, string? immutableGenerationsRoot)
    {
        GenerationBundleManifestLoader.ValidateReleaseId(expectedReleaseId);
        if (immutableGenerationsRoot is not null)
        {
            var root = Path.GetFullPath(immutableGenerationsRoot);
            var expected = Path.GetFullPath(Path.Combine(root, expectedReleaseId));
            if (!string.Equals(Path.GetFullPath(finalDirectory), expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Generation final path is outside the immutable layout.");
            _ = GenerationBundleManifestLoader.SafePayloadPath(root, expectedReleaseId);
        }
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
