using System.Diagnostics;
using System.Text.Json;
using RouterBalancing.Core.Update;

namespace router_balancing.Services;

/// <summary>Chạy generation updater và để Owner điều phối handoff mà không quit UI.</summary>
public sealed class GenerationalUpdateLauncher : IGenerationalUpdateLauncher
{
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
        return process.ExitCode == 0;
    }
}
