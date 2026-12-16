using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.Handoff;
using RouterBalancing.Core.Update;

namespace router_balancing_test.SocketOwner;

public sealed class KeeperOnlyUpdateTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-keeper-only-").FullName;

    [Fact]
    public async Task PrepareKeeperOnlyAsync_MissingUnchangedEvidence_IsRejectedBeforeHandoff()
    {
        var fixture = CreateFixture();
        fixture.Manifest.Components.Clear();
        fixture.Manifest.Components.Add(new ComponentPayload(ComponentKind.Keeper, true, "1.14.0",
            [new ComponentFile("Keeper/RouterBalancing.Keeper.exe", new string('a', 64))]));
        using var registry = new GenerationClientRegistry();
        using var processes = new GenerationProcessRegistry();
        var updates = new GenerationUpdateService(registry, new GenerationHandoffCoordinator(registry), processes,
            currentPayloadRoot: fixture.Current);

        await Assert.ThrowsAsync<InvalidDataException>(() => updates.PrepareKeeperOnlyAsync(
            fixture.Manifest, fixture.Request, CancellationToken.None));
    }

    [Fact]
    public async Task PrepareKeeperOnlyAsync_CombinedPlan_IsRejectedWithManifestError()
    {
        var fixture = CreateFixture();
        var app = fixture.Manifest.Components.Single(component => component.Kind == ComponentKind.App);
        app = app with { Changed = true };
        fixture.Manifest.Components[0] = app;
        using var registry = new GenerationClientRegistry();
        using var processes = new GenerationProcessRegistry();
        var updates = new GenerationUpdateService(registry, new GenerationHandoffCoordinator(registry), processes,
            currentPayloadRoot: fixture.Current);

        await Assert.ThrowsAsync<InvalidDataException>(() => updates.PrepareKeeperOnlyAsync(
            fixture.Manifest, fixture.Request, CancellationToken.None));
    }

    [Fact]
    public async Task PrepareCombinedKeeperAsync_PendingAppChange_ReachesTrustedPackageVerification()
    {
        var fixture = CreateFixture();
        var appPath = Path.Combine(fixture.Candidate, "App", "router-balancing.exe");
        File.WriteAllText(appPath, "new-app");
        var app = fixture.Manifest.Components.Single(component => component.Kind == ComponentKind.App);
        app = app with
        {
            Changed = true,
            Version = "1.14.0",
            Files = app.Files.Select(file => file.Path == "App/router-balancing.exe"
                ? file with { Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(appPath))).ToLowerInvariant() }
                : file).ToList(),
        };
        fixture.Manifest.Components[0] = app;
        File.WriteAllText(Path.Combine(fixture.Candidate, "component-manifest.json"), JsonSerializer.Serialize(fixture.Manifest));
        WriteBundle(fixture.Candidate, "1.14.0");
        using var registry = new GenerationClientRegistry();
        using var processes = new GenerationProcessRegistry();
        var updates = new GenerationUpdateService(registry, new GenerationHandoffCoordinator(registry), processes,
            currentPayloadRoot: fixture.Current);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => updates.PrepareCombinedKeeperAsync(
            fixture.Manifest, fixture.Request, CancellationToken.None));

        Assert.Contains("signature", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PrepareKeeperOnlyAsync_UnchangedHashMismatch_IsRejectedBeforeHandoff()
    {
        var fixture = CreateFixture();
        File.WriteAllText(Path.Combine(fixture.Current, "App", "router-balancing.exe"), "tampered-current");
        using var registry = new GenerationClientRegistry();
        using var processes = new GenerationProcessRegistry();
        var updates = new GenerationUpdateService(registry, new GenerationHandoffCoordinator(registry), processes,
            currentPayloadRoot: fixture.Current);

        await Assert.ThrowsAsync<InvalidDataException>(() => updates.PrepareKeeperOnlyAsync(
            fixture.Manifest, fixture.Request, CancellationToken.None));
    }

    [Fact]
    public async Task PrepareKeeperOnlyAsync_OmittedUnchangedFile_IsRejectedBeforeHandoff()
    {
        var fixture = CreateFixture();
        var owner = fixture.Manifest.Components.Single(component => component.Kind == ComponentKind.Owner);
        owner.Files.Remove(owner.Files.Single(file => file.Path == "Owner/RouterBalancing.SocketOwner.exe"));
        File.Delete(Path.Combine(fixture.Candidate, "Owner", "RouterBalancing.SocketOwner.exe"));
        File.WriteAllText(Path.Combine(fixture.Candidate, "component-manifest.json"),
            System.Text.Json.JsonSerializer.Serialize(fixture.Manifest));
        WriteBundle(fixture.Candidate, "1.14.0");
        using var registry = new GenerationClientRegistry();
        using var processes = new GenerationProcessRegistry();
        var updates = new GenerationUpdateService(registry, new GenerationHandoffCoordinator(registry), processes,
            currentPayloadRoot: fixture.Current);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => updates.PrepareKeeperOnlyAsync(
            fixture.Manifest, fixture.Request, CancellationToken.None));

        Assert.Contains("Unchanged component", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrepareKeeperOnlyAsync_ValidPlan_ReachesTrustedPackageVerification()
    {
        var fixture = CreateFixture();
        using var registry = new GenerationClientRegistry();
        using var processes = new GenerationProcessRegistry();
        var progress = new UpdateProgressReporter();
        var updates = new GenerationUpdateService(registry, new GenerationHandoffCoordinator(registry), processes,
            currentPayloadRoot: fixture.Current, progress: progress);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => updates.PrepareKeeperOnlyAsync(
            fixture.Manifest, fixture.Request, CancellationToken.None));

        Assert.Contains("signature", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ComponentUpdate", progress.Events.Select(entry => entry.Phase));
    }

    private Fixture CreateFixture()
    {
        var current = CreateLayout("old-keeper");
        var candidate = CreateLayout("new-keeper", inGenerations: true);
        var manifest = CreateManifest(candidate);
        File.WriteAllText(Path.Combine(candidate, "component-manifest.json"), JsonSerializer.Serialize(manifest));
        WriteBundle(candidate, "1.14.0");
        var package = Path.Combine(_root, "candidate.zip");
        var signature = package + ".sig";
        File.WriteAllText(package, "package");
        File.WriteAllText(signature, "invalid");
        return new Fixture(current, candidate, manifest, new PrepareHandoffRequest
        {
            ReleaseId = "1.14.0",
            FinalDirectory = candidate,
            PackagePath = package,
            SignaturePath = signature,
            PublicKeyBase64 = "public-key",
        });
    }

    private string CreateLayout(string keeperText, bool inGenerations = false)
    {
        var root = inGenerations
            ? Directory.CreateDirectory(Path.Combine(_root, "Generations", "1.14.0")).FullName
            : Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        Directory.CreateDirectory(Path.Combine(root, "App"));
        Directory.CreateDirectory(Path.Combine(root, "Owner"));
        Directory.CreateDirectory(Path.Combine(root, "Keeper"));
        File.WriteAllText(Path.Combine(root, "router-balancing.exe"), "root");
        File.WriteAllText(Path.Combine(root, "App", "router-balancing.exe"), "app");
        File.WriteAllText(Path.Combine(root, "Owner", "RouterBalancing.SocketOwner.exe"), "owner");
        File.WriteAllText(Path.Combine(root, "Keeper", "RouterBalancing.Keeper.exe"), keeperText);
        foreach (var relative in new[]
        {
            "App/hostfxr.dll", "App/router-balancing.runtimeconfig.json", "Owner/owner-extra.dll",
            "Keeper/hostfxr.dll", "Keeper/RouterBalancing.Keeper.runtimeconfig.json",
            "router-balancing.runtimeconfig.json", "hostfxr.dll", "component-manifest.json",
        })
        {
            File.WriteAllText(Path.Combine(root, relative), "same");
        }
        WriteBundle(root, "1.14.0");
        return root;
    }

    private static ComponentUpdateManifest CreateManifest(string candidate)
    {
        using var bundle = JsonDocument.Parse(File.ReadAllText(Path.Combine(candidate, "bundle.json")));
        var files = bundle.RootElement.GetProperty("files").EnumerateArray()
            .Select(file => new ComponentFile(file.GetProperty("path").GetString()!,
                file.GetProperty("sha256").GetString()!)).ToArray();
        var manifest = new ComponentUpdateManifest
        {
            ReleaseId = "1.14.0",
            ProtocolMajor = 1,
            ProtocolMinorMinimum = 0,
            ProtocolMinorMaximum = 0,
        };
        manifest.Components.Add(new ComponentPayload(ComponentKind.App, false, "1.13.5",
            files.Where(file => file.Path.StartsWith("App/", StringComparison.Ordinal)).ToList()));
        manifest.Components.Add(new ComponentPayload(ComponentKind.Owner, false, "1.13.5",
            files.Where(file => file.Path.StartsWith("Owner/", StringComparison.Ordinal)).ToList()));
        manifest.Components.Add(new ComponentPayload(ComponentKind.Keeper, true, "1.14.0",
            files.Where(file => file.Path.StartsWith("Keeper/", StringComparison.Ordinal)).ToList()));
        return manifest;
    }

    private static void WriteBundle(string root, string releaseId)
    {
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !path.Equals(Path.Combine(root, "bundle.json"), StringComparison.OrdinalIgnoreCase))
            .Select(path => new
            {
                path = Path.GetRelativePath(root, path).Replace('\\', '/'),
                sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(),
            }).ToArray();
        File.WriteAllText(Path.Combine(root, "bundle.json"), JsonSerializer.Serialize(new
        {
            releaseId,
            runtimeIdentifier = "win-x64",
            protocolMajor = 1,
            protocolMinorMinimum = 0,
            protocolMinorMaximum = 0,
            appEntryPoint = "App/router-balancing.exe",
            keeperEntryPoint = "Keeper/RouterBalancing.Keeper.exe",
            files,
        }));
    }

    private sealed record Fixture(string Current, string Candidate, ComponentUpdateManifest Manifest,
        PrepareHandoffRequest Request);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
