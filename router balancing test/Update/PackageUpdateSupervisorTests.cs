using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Core.Update;

namespace router_balancing_test.Update;

public sealed class PackageUpdateSupervisorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-package-supervisor-").FullName;

    [Fact]
    public void Prepare_ReturnsIncludedUpdaterFromVerifiedStaging()
    {
        using var key = new TestSigningKey();
        var package = CreatePackage(key, "1.14.0");
        var staging = Path.Combine(_root, "staging");

        var prepared = PackageUpdateSupervisor.Prepare(package.ZipPath, package.SignaturePath,
            "1.14.0", staging, key.PublicKeyBase64);

        Assert.Equal(Path.Combine(prepared.StagingDirectory, "App", "RouterBalancing.Updater.exe"),
            prepared.ExecutablePath);
        Assert.Equal(Path.Combine(prepared.StagingDirectory, "App"), prepared.WorkingDirectory);
        Assert.StartsWith(Path.GetFullPath(staging), prepared.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(prepared.ExecutablePath));
    }

    [Fact]
    public void Prepare_InvalidSignature_ThrowsBeforeExtract()
    {
        using var key = new TestSigningKey();
        var package = CreatePackage(key, "1.14.0");
        File.WriteAllText(package.SignaturePath, "not-a-signature");
        var staging = Path.Combine(_root, "staging");

        Assert.Throws<InvalidDataException>(() => PackageUpdateSupervisor.Prepare(package.ZipPath,
            package.SignaturePath, "1.14.0", staging, key.PublicKeyBase64));

        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public void Prepare_ManifestHashMismatch_Throws()
    {
        using var key = new TestSigningKey();
        var package = CreatePackage(key, "1.14.0", tamperAfterManifest: true);
        var staging = Path.Combine(_root, "staging");

        Assert.Throws<InvalidDataException>(() => PackageUpdateSupervisor.Prepare(package.ZipPath,
            package.SignaturePath, "1.14.0", staging, key.PublicKeyBase64));
    }

    [Fact]
    public void Prepare_MissingIncludedUpdater_Throws()
    {
        using var key = new TestSigningKey();
        var package = CreatePackage(key, "1.14.0", includeUpdater: false);
        var staging = Path.Combine(_root, "staging");

        Assert.Throws<InvalidDataException>(() => PackageUpdateSupervisor.Prepare(package.ZipPath,
            package.SignaturePath, "1.14.0", staging, key.PublicKeyBase64));
    }

    [Fact]
    public void Prepare_TraversalEntry_ThrowsWithoutWritingOutside()
    {
        using var key = new TestSigningKey();
        var zip = Path.Combine(_root, "traversal.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../outside.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("outside");
        }
        var signature = zip + ".sig";
        File.WriteAllText(signature, key.SignToBase64(File.ReadAllBytes(zip)));
        var staging = Path.Combine(_root, "staging");

        Assert.Throws<InvalidDataException>(() => PackageUpdateSupervisor.Prepare(zip, signature,
            "1.14.0", staging, key.PublicKeyBase64));
        Assert.False(File.Exists(Path.Combine(_root, "outside.txt")));
    }

    private Package CreatePackage(TestSigningKey key, string releaseId, bool includeUpdater = true,
        bool tamperAfterManifest = false)
    {
        var payload = Directory.CreateDirectory(Path.Combine(_root, "payload-" + Guid.NewGuid().ToString("N"))).FullName;
        var files = new Dictionary<string, string>
        {
            ["router-balancing.exe"] = "root",
            ["router-balancing.runtimeconfig.json"] = "root-config",
            ["hostfxr.dll"] = "host",
            ["App/router-balancing.exe"] = "app",
            ["App/hostfxr.dll"] = "host",
            ["App/router-balancing.runtimeconfig.json"] = "app-config",
            ["Keeper/RouterBalancing.Keeper.exe"] = "keeper",
            ["Keeper/hostfxr.dll"] = "host",
            ["Keeper/RouterBalancing.Keeper.runtimeconfig.json"] = "keeper-config",
            ["component-manifest.json"] = "{}",
        };
        if (includeUpdater) files["App/RouterBalancing.Updater.exe"] = "included-updater";
        foreach (var (relative, content) in files)
        {
            var path = Path.Combine(payload, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
        var manifest = new GenerationBundleManifest
        {
            ReleaseId = releaseId,
            RuntimeIdentifier = "win-x64",
            ProtocolMajor = 1,
            ProtocolMinorMinimum = 0,
            ProtocolMinorMaximum = 0,
            AppEntryPoint = "App/router-balancing.exe",
            KeeperEntryPoint = "Keeper/RouterBalancing.Keeper.exe",
            Files = Directory.EnumerateFiles(payload, "*", SearchOption.AllDirectories)
                .Where(path => !path.Equals(Path.Combine(payload, "bundle.json"), StringComparison.OrdinalIgnoreCase))
                .Select(path => new GenerationBundleFile(Path.GetRelativePath(payload, path).Replace('\\', '/'),
                    Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant()))
                .ToArray(),
        };
        File.WriteAllText(Path.Combine(payload, "bundle.json"), JsonSerializer.Serialize(manifest,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        if (tamperAfterManifest)
            File.WriteAllText(Path.Combine(payload, "App", "RouterBalancing.Updater.exe"), "tampered");
        var zip = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        ZipFile.CreateFromDirectory(payload, zip);
        var signature = zip + ".sig";
        File.WriteAllText(signature, key.SignToBase64(File.ReadAllBytes(zip)));
        return new Package(zip, signature);
    }

    private sealed record Package(string ZipPath, string SignaturePath);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
