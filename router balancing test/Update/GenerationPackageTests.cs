using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Core.Storage;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.Updater;

namespace router_balancing_test.Update;

/// <summary>Kiểm tra immutable generation layout, safe staging và Owner package revalidation.</summary>
public sealed class GenerationPackageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rb-generation-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Validator_ReadsManifestAndVerifiesEveryPayloadHash()
    {
        var staging = CreateGeneration("release-a");

        var manifest = GenerationPackageValidator.Validate(staging, "release-a", "win-x64");

        Assert.Equal("release-a", manifest.ReleaseId);
        Assert.Equal("App/router-balancing.exe", manifest.AppEntryPoint);
        File.WriteAllText(Path.Combine(staging, "Keeper", "RouterBalancing.Keeper.exe"), "tampered");
        Assert.Throws<InvalidDataException>(() => GenerationPackageValidator.Validate(staging, "release-a", "win-x64"));
    }

    [Fact]
    public void Validator_UnlistedFile_ReportsRelativePath()
    {
        var staging = CreateGeneration("release-a");
        File.WriteAllText(Path.Combine(staging, "unlisted-file.txt"), "unexpected");

        var error = Assert.Throws<InvalidDataException>(() =>
            GenerationPackageValidator.Validate(staging, "release-a", "win-x64"));

        Assert.Contains("unlisted-file.txt", error.Message);
    }

    [Fact]
    public void Validator_OperatorBackupConfig_IsPersistentData()
    {
        var staging = CreateGeneration("release-a");
        Directory.CreateDirectory(Path.Combine(staging, "operator-backup"));
        File.WriteAllText(Path.Combine(staging, "operator-backup", "config.json"), "keep");

        var manifest = GenerationPackageValidator.Validate(staging, "release-a", "win-x64");

        Assert.Equal("release-a", manifest.ReleaseId);
    }

    [Fact]
    public void Validator_WebViewRuntimeLayouts_ArePersistentData()
    {
        var staging = CreateGeneration("release-a");
        var artifact = Path.Combine(staging, "App", "router-balancing.exe.WebView2",
            "EBWebView", "BrowserMetrics", "BrowserMetrics-test.pma");
        Directory.CreateDirectory(Path.GetDirectoryName(artifact)!);
        File.WriteAllText(artifact, "cache");
        var legacyArtifact = Path.Combine(staging, "router-balancing.exe.WebView2",
            "EBWebView", "BrowserMetrics", "BrowserMetrics-legacy.pma");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyArtifact)!);
        File.WriteAllText(legacyArtifact, "legacy-cache");

        var manifest = GenerationPackageValidator.Validate(staging, "release-a", "win-x64");

        Assert.Equal("release-a", manifest.ReleaseId);
    }

    [Fact]
    public void Extraction_RejectsTraversalAndSymlinkWithoutWritingOutsideStaging()
    {
        Directory.CreateDirectory(_root);
        var traversal = Path.Combine(_root, "traversal.zip");
        using (var archive = ZipFile.Open(traversal, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("../escape.txt").Open());
            writer.Write("escape");
        }
        var symlink = Path.Combine(_root, "symlink.zip");
        using (var archive = ZipFile.Open(symlink, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("App/link");
            entry.ExternalAttributes = unchecked((int)0xA1FF0000);
            using var writer = new StreamWriter(entry.Open());
            writer.Write("target");
        }

        Assert.Throws<InvalidDataException>(() => UpdateStager.ExtractToUniqueStaging(traversal,
            Path.Combine(_root, "staging-a")));
        Assert.Throws<InvalidDataException>(() => UpdateStager.ExtractToUniqueStaging(symlink,
            Path.Combine(_root, "staging-b")));
        Assert.False(File.Exists(Path.Combine(_root, "escape.txt")));
    }

    [Fact]
    public void Staging_IsUniqueSameVolumeAndFinalRenameIsImmutable()
    {
        var source = CreateGeneration("release-a");
        var zip = Path.Combine(_root, "release.zip");
        ZipFile.CreateFromDirectory(source, zip);
        var first = UpdateStager.ExtractToUniqueStaging(zip, Path.Combine(_root, "work"));
        var second = UpdateStager.ExtractToUniqueStaging(zip, Path.Combine(_root, "work"));

        Assert.NotEqual(first, second);
        var generations = Path.Combine(_root, "Generations");
        var final = UpdateStager.CommitGeneration(first, generations, "release-a");
        var before = File.ReadAllBytes(Path.Combine(final, "App", "router-balancing.exe"));
        Assert.Equal(final, UpdateStager.CommitGeneration(second, generations, "release-a", zip));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(final, "App", "router-balancing.exe")));
        Assert.Throws<InvalidDataException>(() => UpdateStager.CommitGeneration(second,
            "D:\\different-volume\\Generations", "other-release"));
    }

    [Fact]
    public void ExistingGeneration_WithSameManifestButTamperedPayload_IsRejected()
    {
        var source = CreateGeneration("release-a");
        var zip = Path.Combine(_root, "release.zip");
        ZipFile.CreateFromDirectory(source, zip);
        var first = UpdateStager.ExtractToUniqueStaging(zip, Path.Combine(_root, "work"));
        var second = UpdateStager.ExtractToUniqueStaging(zip, Path.Combine(_root, "work"));
        var generations = Path.Combine(_root, "Generations");
        var final = UpdateStager.CommitGeneration(first, generations, "release-a");
        File.AppendAllText(Path.Combine(final, "App", "router-balancing.exe"), "tampered");

        Assert.Throws<InvalidDataException>(() =>
            UpdateStager.CommitGeneration(second, generations, "release-a", zip));
    }

    [Fact]
    public void OwnerInspector_RevalidatesSignatureHashAndFinalPath()
    {
        using var key = new TestSigningKey();
        var source = CreateGeneration("release-a");
        var generations = Path.Combine(_root, "Generations");
        var final = Path.Combine(generations, "release-a");
        Directory.CreateDirectory(generations);
        Directory.Move(source, final);
        var zip = Path.Combine(_root, "release.zip");
        ZipFile.CreateFromDirectory(final, zip);
        var signature = Path.Combine(_root, "release.sig");
        File.WriteAllText(signature, key.SignToBase64(File.ReadAllBytes(zip)));

        var manifest = GenerationPackageInspector.Validate(final, generations, "release-a", zip, signature,
            key.PublicKeyBase64);
        Assert.Equal("release-a", manifest.ReleaseId);
        GenerationPackageValidator.ValidateSignature(zip, signature, key.PublicKeyBase64);
        Assert.Throws<InvalidDataException>(() => GenerationPackageInspector.Validate(final, _root,
            "release-a", zip, signature, key.PublicKeyBase64));
        File.AppendAllText(zip, "tamper");
        Assert.Throws<InvalidDataException>(() => GenerationPackageInspector.Validate(final, generations,
            "release-a", zip, signature, key.PublicKeyBase64));
        Assert.Throws<InvalidDataException>(() => GenerationPackageValidator.ValidateSignature(
            zip, signature, key.PublicKeyBase64));
    }

    [Fact]
    public void OwnerInspector_AcceptsVerifiedCandidateOutsideImmutableLayout()
    {
        using var key = new TestSigningKey();
        var source = CreateGeneration("release-a");
        var staging = Path.Combine(_root, "staging", "package-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(staging)!);
        Directory.Move(source, staging);
        var zip = Path.Combine(_root, "candidate.zip");
        ZipFile.CreateFromDirectory(staging, zip);
        var signature = zip + ".sig";
        File.WriteAllText(signature, key.SignToBase64(File.ReadAllBytes(zip)));

        var manifest = GenerationPackageInspector.ValidateCandidate(staging, "release-a", zip, signature,
            key.PublicKeyBase64);

        Assert.Equal("release-a", manifest.ReleaseId);
    }

    [Fact]
    public async Task PublishScript_FromPrepublishedSources_CreatesManifestAndRefusesOverwrite()
    {
        var app = Path.Combine(_root, "input-app");
        var keeper = Path.Combine(_root, "input-keeper");
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(keeper);
        File.WriteAllText(Path.Combine(app, "router-balancing.exe"), "app");
        File.WriteAllText(Path.Combine(keeper, "RouterBalancing.Keeper.exe"), "keeper");
        var output = Path.Combine(_root, "published");
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "scripts", "publish-generation.ps1"));

        var exit = await RunPowerShell(script, ["-ReleaseId", "release-a", "-OutputRoot", output,
            "-AppSource", app, "-KeeperSource", keeper]);

        Assert.Equal(0, exit);
        var final = Path.Combine(output, "Generations", "release-a");
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(final, "bundle.json")));
        Assert.Equal("release-a", document.RootElement.GetProperty("releaseId").GetString());
        Assert.Equal(2, document.RootElement.GetProperty("files").GetArrayLength());
        var overwrite = await RunPowerShell(script, ["-ReleaseId", "release-a", "-OutputRoot", output,
            "-AppSource", app, "-KeeperSource", keeper]);
        Assert.NotEqual(0, overwrite);
    }

    [Fact]
    public async Task PublishScript_AdditionalPayload_IncludesEveryFileAndHash()
    {
        var app = Path.Combine(_root, "input-app");
        var keeper = Path.Combine(_root, "input-keeper");
        var additional = Path.Combine(_root, "additional");
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(keeper);
        Directory.CreateDirectory(Path.Combine(additional, "LegacyMigration"));
        File.WriteAllText(Path.Combine(app, "router-balancing.exe"), "app");
        File.WriteAllText(Path.Combine(keeper, "RouterBalancing.Keeper.exe"), "keeper");
        File.WriteAllText(Path.Combine(additional, "router-balancing.exe"), "bootstrapper");
        File.WriteAllText(Path.Combine(additional, "LegacyRecovery.cmd"), "recovery");
        File.WriteAllText(Path.Combine(additional, "LegacyMigration", "package.zip"), "nested-zip");
        File.WriteAllText(Path.Combine(additional, "LegacyMigration", "package.zip.sig"), "nested-signature");
        var output = Path.Combine(_root, "published");
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "scripts", "publish-generation.ps1"));

        var exit = await RunPowerShell(script, ["-ReleaseId", "release-a", "-OutputRoot", output,
            "-AppSource", app, "-KeeperSource", keeper, "-AdditionalPayloadDirectory", additional]);

        Assert.Equal(0, exit);
        var final = Path.Combine(output, "Generations", "release-a");
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(final, "bundle.json")));
        Assert.Equal(6, document.RootElement.GetProperty("files").GetArrayLength());
        var nested = document.RootElement.GetProperty("files").EnumerateArray().Single(file =>
            file.GetProperty("path").GetString() == "LegacyMigration/package.zip");
        Assert.Equal(Hash(Path.Combine(final, "LegacyMigration", "package.zip")),
            nested.GetProperty("sha256").GetString());
        Assert.True(File.Exists(Path.Combine(final, "router-balancing.exe")));
        Assert.True(File.Exists(Path.Combine(final, "LegacyRecovery.cmd")));
    }

    [Fact]
    public async Task PublishScript_AdditionalManifestOrCollision_IsRejectedWithoutFinalPayload()
    {
        var app = Path.Combine(_root, "input-app");
        var keeper = Path.Combine(_root, "input-keeper");
        var additional = Path.Combine(_root, "additional");
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(keeper);
        Directory.CreateDirectory(additional);
        File.WriteAllText(Path.Combine(app, "router-balancing.exe"), "app");
        File.WriteAllText(Path.Combine(keeper, "RouterBalancing.Keeper.exe"), "keeper");
        File.WriteAllText(Path.Combine(additional, "bundle.json"), "attacker-controlled");
        var output = Path.Combine(_root, "published");
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "scripts", "publish-generation.ps1"));

        var manifestExit = await RunPowerShell(script, ["-ReleaseId", "release-a", "-OutputRoot", output,
            "-AppSource", app, "-KeeperSource", keeper, "-AdditionalPayloadDirectory", additional]);

        Assert.NotEqual(0, manifestExit);
        Assert.False(Directory.Exists(Path.Combine(output, "Generations", "release-a")));

        File.Delete(Path.Combine(additional, "bundle.json"));
        Directory.CreateDirectory(Path.Combine(additional, "App"));
        File.WriteAllText(Path.Combine(additional, "App", "router-balancing.exe"), "collision");
        var collisionExit = await RunPowerShell(script, ["-ReleaseId", "release-a", "-OutputRoot", output,
            "-AppSource", app, "-KeeperSource", keeper, "-AdditionalPayloadDirectory", additional]);

        Assert.NotEqual(0, collisionExit);
        Assert.False(Directory.Exists(Path.Combine(output, "Generations", "release-a")));
    }

    [Fact]
    public void InstallJournal_ReconcilesRenameBeforeCommitRecord()
    {
        var now = DateTimeOffset.UtcNow;
        var journal = new GenerationInstallJournal(_root, () => now);
        var staging = CreateGeneration("release-a");
        journal.RecordStaged("release-a", staging);
        var final = Path.Combine(_root, "Generations", "release-a");
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        Directory.Move(staging, final);

        journal.Reconcile();

        Assert.Equal(GenerationInstallState.Committed, journal.Get("release-a")!.State);
        Assert.Equal(final, journal.Get("release-a")!.PayloadPath);
    }

    [Fact]
    public void InstallJournal_QuarantinesInvalidStagingAndDefersCleanup()
    {
        var now = DateTimeOffset.UtcNow;
        var journal = new GenerationInstallJournal(_root, () => now);
        var staging = CreateGeneration("release-b");
        File.WriteAllText(Path.Combine(staging, "App", "router-balancing.exe"), "corrupt");
        journal.RecordStaged("release-b", staging);

        journal.Reconcile();
        journal.CleanupQuarantined(TimeSpan.FromDays(1));
        var beforeExpiry = Directory.Exists(staging);
        now = now.AddDays(2);
        journal.CleanupQuarantined(TimeSpan.FromDays(1));

        Assert.Equal(GenerationInstallState.Quarantined, journal.Get("release-b")!.State);
        Assert.True(beforeExpiry);
        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public void SchemaGate_RejectsBreakingMajorBeforeHandoff()
    {
        DbInitializer.EnsureHandoffSchemaCompatible(currentMajor: 4, requiredMajor: 4);

        Assert.Throws<InvalidOperationException>(() =>
            DbInitializer.EnsureHandoffSchemaCompatible(currentMajor: 4, requiredMajor: 5));
    }

    [Fact]
    public async Task ElevatedBroker_CannotInvokeOwnerPreparation()
    {
        var broker = new UnelevatedUpdateBroker(() => true);
        var called = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => broker.PrepareOwnerAsync(
            Path.Combine(_root, "Generations", "release-a"), () =>
            {
                called = true;
                return Task.CompletedTask;
            }));

        Assert.False(called);
    }

    [Fact]
    public async Task UnelevatedBroker_ForwardsFinalPathToOwnerPreparation()
    {
        var broker = new UnelevatedUpdateBroker(() => false);
        var final = Path.Combine(_root, "Generations", "release-a");
        string? received = null;

        await broker.PrepareOwnerAsync(final, () =>
        {
            received = final;
            return Task.CompletedTask;
        });

        Assert.Equal(final, received);
    }

    private string CreateGeneration(string releaseId)
    {
        var directory = Path.Combine(_root, "source-" + Guid.NewGuid().ToString("N"));
        var app = Directory.CreateDirectory(Path.Combine(directory, "App"));
        var keeper = Directory.CreateDirectory(Path.Combine(directory, "Keeper"));
        File.WriteAllText(Path.Combine(app.FullName, "router-balancing.exe"), "app-binary");
        File.WriteAllText(Path.Combine(keeper.FullName, "RouterBalancing.Keeper.exe"), "keeper-binary");
        const string runtimeConfig = "{\"runtimeOptions\":{\"includedFrameworks\":[{\"name\":\"Microsoft.NETCore.App\"}]}}";
        File.WriteAllText(Path.Combine(app.FullName, "router-balancing.runtimeconfig.json"), runtimeConfig);
        File.WriteAllText(Path.Combine(keeper.FullName, "RouterBalancing.Keeper.runtimeconfig.json"), runtimeConfig);
        File.WriteAllText(Path.Combine(app.FullName, "hostfxr.dll"), "host");
        File.WriteAllText(Path.Combine(keeper.FullName, "hostfxr.dll"), "host");
        var manifest = new GenerationBundleManifest
        {
            ReleaseId = releaseId,
            RuntimeIdentifier = "win-x64",
            ProtocolMajor = 1,
            ProtocolMinorMinimum = 0,
            ProtocolMinorMaximum = 0,
            AppEntryPoint = "App/router-balancing.exe",
            KeeperEntryPoint = "Keeper/RouterBalancing.Keeper.exe",
            Files =
            [
                new GenerationBundleFile("App/router-balancing.exe", Hash(Path.Combine(app.FullName, "router-balancing.exe"))),
                new GenerationBundleFile("App/router-balancing.runtimeconfig.json", Hash(Path.Combine(app.FullName, "router-balancing.runtimeconfig.json"))),
                new GenerationBundleFile("App/hostfxr.dll", Hash(Path.Combine(app.FullName, "hostfxr.dll"))),
                new GenerationBundleFile("Keeper/RouterBalancing.Keeper.exe", Hash(Path.Combine(keeper.FullName, "RouterBalancing.Keeper.exe"))),
                new GenerationBundleFile("Keeper/RouterBalancing.Keeper.runtimeconfig.json", Hash(Path.Combine(keeper.FullName, "RouterBalancing.Keeper.runtimeconfig.json"))),
                new GenerationBundleFile("Keeper/hostfxr.dll", Hash(Path.Combine(keeper.FullName, "hostfxr.dll"))),
            ],
        };
        File.WriteAllText(Path.Combine(directory, "bundle.json"), JsonSerializer.Serialize(manifest));
        return directory;
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))
        .ToLowerInvariant();

    private static async Task<int> RunPowerShell(string script, IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo { FileName = "pwsh", UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(script);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start pwsh.");
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
