using System.Security.Cryptography;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Updater;

namespace router_balancing_test.Update;

public sealed class BundleManifestWriterTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-bundle-writer-").FullName;

    [Fact]
    public void Write_ExcludesPersistentData_SurvivesRuntimeContentChanges()
    {
        CreatePayloadLayout();
        // Dữ liệu runtime thật sống ngoài signed manifest: nếu bundle liệt kê chúng,
        // LoadAndValidate lần kế tiếp vỡ vì disk-scan loại persistent data khỏi so sánh.
        Directory.CreateDirectory(Path.Combine(_root, "operator-backup"));
        File.WriteAllText(Path.Combine(_root, "operator-backup", "config.json"), "{\"version\":1}");
        Directory.CreateDirectory(Path.Combine(_root, "App", "router-balancing.exe.WebView2"));
        File.WriteAllText(Path.Combine(_root, "App", "router-balancing.exe.WebView2", "Cache.dat"), "cache");

        BundleManifestWriter.Write(_root, Template());

        var manifest = GenerationBundleManifestLoader.LoadAndValidate(_root, "1.14.0", "win-x64");
        Assert.DoesNotContain(manifest.Files,
            file => file.Path.StartsWith("operator-backup/", StringComparison.Ordinal));
        Assert.DoesNotContain(manifest.Files,
            file => file.Path.Contains("WebView2", StringComparison.Ordinal));
        Assert.Contains(manifest.Files, file => file.Path == "router-balancing.exe");
        // Entries sắp theo path để bundle deterministic.
        var paths = manifest.Files.Select(file => file.Path).ToArray();
        Assert.Equal(paths.OrderBy(path => path, StringComparer.Ordinal), paths);

        // Đổi nội dung persistent data (được phép lúc runtime) → bundle không đổi → validate vẫn pass.
        File.WriteAllText(Path.Combine(_root, "operator-backup", "config.json"), "{\"version\":2}");
        File.WriteAllText(Path.Combine(_root, "App", "router-balancing.exe.WebView2", "Cache.dat"), "changed");
        _ = GenerationBundleManifestLoader.LoadAndValidate(_root, "1.14.0", "win-x64");
    }

    [Fact]
    public void Write_TakesIdentityFromTemplate_FilesFromDisk()
    {
        CreatePayloadLayout();
        File.WriteAllText(Path.Combine(_root, "router-balancing.exe"), "install-root-content");

        BundleManifestWriter.Write(_root, Template());

        var manifest = GenerationBundleManifestLoader.LoadAndValidate(_root, "1.14.0", "win-x64");
        Assert.Equal("1.14.0", manifest.ReleaseId);
        Assert.Equal("win-x64", manifest.RuntimeIdentifier);
        Assert.Equal("App/router-balancing.exe", manifest.AppEntryPoint);
        Assert.Equal("Keeper/RouterBalancing.Keeper.exe", manifest.KeeperEntryPoint);
        // Mọi file trên disk (trừ bundle.json + persistent data) đều được mô tả với hash thật.
        var rootEntry = manifest.Files.Single(file => file.Path == "router-balancing.exe");
        Assert.Equal(Hash(Path.Combine(_root, "router-balancing.exe")), rootEntry.Sha256);
        Assert.Contains(manifest.Files, file => file.Path == "Owner/RouterBalancing.SocketOwner.exe");
    }

    private void CreatePayloadLayout()
    {
        foreach (var directory in new[] { "App", "Owner", "Keeper" })
            Directory.CreateDirectory(Path.Combine(_root, directory));
        File.WriteAllText(Path.Combine(_root, "router-balancing.exe"), "root");
        File.WriteAllText(Path.Combine(_root, "router-balancing.runtimeconfig.json"), "same");
        File.WriteAllText(Path.Combine(_root, "hostfxr.dll"), "same");
        File.WriteAllText(Path.Combine(_root, "App", "router-balancing.exe"), "app");
        File.WriteAllText(Path.Combine(_root, "App", "hostfxr.dll"), "same");
        File.WriteAllText(Path.Combine(_root, "App", "router-balancing.runtimeconfig.json"), "same");
        File.WriteAllText(Path.Combine(_root, "Owner", "RouterBalancing.SocketOwner.exe"), "owner");
        File.WriteAllText(Path.Combine(_root, "Keeper", "RouterBalancing.Keeper.exe"), "keeper");
        File.WriteAllText(Path.Combine(_root, "Keeper", "hostfxr.dll"), "same");
        File.WriteAllText(Path.Combine(_root, "Keeper", "RouterBalancing.Keeper.runtimeconfig.json"), "same");
        File.WriteAllText(Path.Combine(_root, "component-manifest.json"), "same");
    }

    private static GenerationBundleManifest Template() => new()
    {
        ReleaseId = "1.14.0",
        RuntimeIdentifier = "win-x64",
        ProtocolMajor = 1,
        ProtocolMinorMinimum = 0,
        ProtocolMinorMaximum = 0,
        AppEntryPoint = "App/router-balancing.exe",
        KeeperEntryPoint = "Keeper/RouterBalancing.Keeper.exe",
    };

    private static string Hash(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
