using System.Diagnostics;
using System.Text.Json;
using RouterBalancing.Core.Update;
using RouterBalancing.SocketOwner.ControlPlane;

namespace router_balancing.Services;

/// <summary>Chạy generation updater và để Owner điều phối handoff mà không quit UI.</summary>
public sealed class GenerationalUpdateLauncher : IGenerationalUpdateLauncher
{
    private static async Task<RouterBalancing.Contracts.Owner.V1.HandoffSnapshot> WaitForCommitAsync(
        OwnerControlGrpcClient owner)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            var snapshot = await owner.GetHandoffAsync();
            if (snapshot.State == "Committed") return snapshot;
            if (snapshot.State is "Aborted" or "Faulted" or "RecoveryRequired")
                throw new InvalidOperationException($"Handoff failed: {snapshot.State} {snapshot.FailureReason}");
            await Task.Delay(100);
        }
        throw new TimeoutException("Handoff did not commit.");
    }

    private readonly string _launchSettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "router-balancing", "owner-launch.json");

    /// <inheritdoc/>
    public async Task<bool> PrepareAsync(string zipPath, string releaseId)
    {
        var settings = JsonSerializer.Deserialize<OwnerControlClientFactory.OwnerLaunchSettings>(
            await File.ReadAllTextAsync(_launchSettingsPath))
            ?? throw new InvalidOperationException("Owner launch settings are invalid.");
        var generationsRoot = Directory.GetParent(settings.GenerationDirectory)?.FullName
            ?? throw new InvalidOperationException("Generation directory has no parent.");
        var updater = Path.Combine(AppContext.BaseDirectory, "RouterBalancing.Updater.exe");
        var start = new ProcessStartInfo { FileName = updater, UseShellExecute = false };
        start.ArgumentList.Add("--generation");
        start.ArgumentList.Add("--zip");
        start.ArgumentList.Add(zipPath);
        start.ArgumentList.Add("--signature");
        start.ArgumentList.Add(zipPath + ".sig");
        start.ArgumentList.Add("--public-key");
        start.ArgumentList.Add(PackageSignatureVerifier.ReleasePublicKeyBase64);
        start.ArgumentList.Add("--release-id");
        start.ArgumentList.Add(releaseId);
        start.ArgumentList.Add("--staging-root");
        start.ArgumentList.Add(Path.Combine(generationsRoot, "staging"));
        start.ArgumentList.Add("--generations-root");
        start.ArgumentList.Add(generationsRoot);
        start.ArgumentList.Add("--owner-role-directory");
        start.ArgumentList.Add(settings.RoleDirectory);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Generation updater could not be started.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) return false;
        var roleBootstrap = new OwnerRoleBootstrap(settings.RoleDirectory);
        using var owner = new OwnerControlGrpcClient(await roleBootstrap.ReadCurrentAsync(OwnerRole.Updater));
        var committed = await WaitForCommitAsync(owner);
        var finalDirectory = Path.Combine(generationsRoot, releaseId);
        var current = new { releaseId, generationDirectory = finalDirectory };
        var currentPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "router-balancing", "current-generation.json");
        File.WriteAllText(currentPath, JsonSerializer.Serialize(current));
        Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(finalDirectory, "App", "router-balancing.exe"),
            WorkingDirectory = Path.Combine(finalDirectory, "App"),
            UseShellExecute = true,
        });
        _ = committed;
        return true;
    }
}
