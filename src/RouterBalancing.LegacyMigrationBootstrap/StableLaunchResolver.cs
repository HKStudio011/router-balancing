using System.Text.Json;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Core.Logging;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Quyết định root entrypoint có migrate hay chain-load generation đã commit.</summary>
public enum StableLaunchMode
{
    Migrate,
    StableLaunch,
    RecoveryRequired,
}

/// <summary>Kết quả resolve không chứa role capability hoặc package contents.</summary>
public sealed record StableLaunchDecision(StableLaunchMode Mode, string? AppExecutable = null,
    string? Error = null, string? GenerationDirectory = null, bool MissingGeneration = false);

/// <summary>Resolve committed launch record mà không probe hoặc thay đổi Owner state.</summary>
public static class StableLaunchResolver
{
    /// <summary>Trả StableLaunch chỉ khi recorded App/Owner đều thuộc cùng generation hợp lệ trong install root.</summary>
    public static StableLaunchDecision Resolve(string installRoot, string stateDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        ArgumentException.ThrowIfNullOrEmpty(stateDirectory);
        var currentRoot = Path.GetFullPath(installRoot);
        // Hop released v1.12.4 có App/Owner ở root nhưng vẫn phải chạy migration guard một lần.
        var legacyMigration = File.Exists(Path.Combine(currentRoot, "LegacyMigration", "metadata.json"));
        var currentApp = Path.Combine(currentRoot, "App", "router-balancing.exe");
        var currentOwner = Path.Combine(currentRoot, "Owner", "RouterBalancing.SocketOwner.exe");
        if (!legacyMigration && File.Exists(currentApp) && File.Exists(currentOwner))
            return new StableLaunchDecision(StableLaunchMode.StableLaunch, currentApp,
                GenerationDirectory: currentRoot);

        var recordPath = Path.Combine(stateDirectory, "owner-launch.json");
        if (!File.Exists(recordPath)) return new StableLaunchDecision(StableLaunchMode.Migrate);

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(recordPath));
            if (!document.RootElement.TryGetProperty("generationDirectory", out var generationProperty)
                || generationProperty.GetString() is not { Length: > 0 } generationValue)
                return Recovery("Committed launch record has no generation directory.");
            if (!document.RootElement.TryGetProperty("ownerExecutablePath", out var ownerProperty)
                || ownerProperty.GetString() is not { Length: > 0 } ownerValue)
                return Recovery("Committed launch record has no Owner executable.");

            var root = Path.GetFullPath(installRoot);
            var generationsRoot = Path.GetFullPath(Path.Combine(root, "Generations"));
            var generation = Path.GetFullPath(generationValue);
            if (!string.Equals(Directory.GetParent(generation)?.FullName, generationsRoot,
                    StringComparison.OrdinalIgnoreCase))
                return Recovery("Committed generation is outside the install root.");

            var releaseId = Path.GetFileName(generation);
            _ = GenerationBundleManifestLoader.SafePayloadPath(generationsRoot, releaseId);
            var app = GenerationBundleManifestLoader.SafePayloadPath(generation, "App/router-balancing.exe");
            var owner = GenerationBundleManifestLoader.SafePayloadPath(
                generation, "Owner/RouterBalancing.SocketOwner.exe");
            if (!string.Equals(Path.GetFullPath(ownerValue), owner, StringComparison.OrdinalIgnoreCase))
                return Recovery("Committed Owner executable is outside the recorded generation.");
            if (!Directory.Exists(generation))
                return new StableLaunchDecision(StableLaunchMode.RecoveryRequired,
                    Error: "Committed generation is missing its App or Owner executable.",
                    GenerationDirectory: generation, MissingGeneration: true);
            if (!File.Exists(app) || !File.Exists(owner))
                return Recovery("Committed generation is missing its App or Owner executable.");

            // Guard vẫn hiện diện nghĩa là cleanup chưa commit; không stable-launch nested và bỏ qua nó.
            return legacyMigration
                ? new StableLaunchDecision(StableLaunchMode.Migrate)
                : new StableLaunchDecision(StableLaunchMode.StableLaunch, app);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException
            or UnauthorizedAccessException or ArgumentException)
        {
            return Recovery("Committed launch record is invalid: " + SensitiveDataRedactor.Redact(ex.Message));
        }
    }

    private static StableLaunchDecision Recovery(string error) =>
        new(StableLaunchMode.RecoveryRequired, Error: error);
}
