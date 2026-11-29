using System.Security.Cryptography;
using RouterBalancing.Contracts.Generations;

namespace RouterBalancing.Updater;

/// <summary>Revalidate manifest và toàn bộ payload trước khi final rename.</summary>
internal static class GenerationPackageValidator
{
    internal static GenerationBundleManifest Validate(string stagingDirectory, string releaseId,
        string runtimeIdentifier) => GenerationBundleManifestLoader.LoadAndValidate(
            stagingDirectory, releaseId, runtimeIdentifier);

    internal static void ValidateSignature(string packagePath, string signaturePath, string publicKeyBase64)
    {
        try
        {
            var signature = Convert.FromBase64String(File.ReadAllText(signaturePath).Trim());
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64), out _);
            if (!key.VerifyHash(SHA256.HashData(File.ReadAllBytes(packagePath)), signature))
                throw new InvalidDataException("Generation package signature is invalid.");
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or IOException)
        {
            throw new InvalidDataException("Generation package signature is invalid.", ex);
        }
    }
}
