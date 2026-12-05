using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Updater;

namespace router_balancing_test.Update;

public sealed class LegacyBridgePackageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-legacy-bridge-").FullName;

    [Fact]
    public async Task PublishLegacyBridge_CreatesSignedNestedAndCoveredOuterPayload()
    {
        var app = CreatePayload("app", "router-balancing.exe");
        var keeper = CreatePayload("keeper", "RouterBalancing.Keeper.exe");
        var owner = CreatePayload("owner", "RouterBalancing.SocketOwner.exe");
        var bootstrapper = Path.Combine(_root, "bootstrapper");
        var legacy = await CreateLegacyBackup();
        Directory.CreateDirectory(bootstrapper);
        File.WriteAllText(Path.Combine(bootstrapper, "router-balancing.exe"), "single-file-bootstrapper");
        File.WriteAllText(Path.Combine(bootstrapper, "RouterBalancing.Contracts.pdb"), "symbols-not-payload");
        using var key = ECDsa.Create();
        var privateKey = Convert.ToBase64String(key.ExportPkcs8PrivateKey());
        var publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        Environment.SetEnvironmentVariable("UPDATE_SIGNING_KEY", privateKey);
        try
        {
            var result = await RunPowerShell(["-ReleaseId", "1.13.4", "-PackageId", "v1.13.4",
                "-OutputRoot", Path.Combine(_root, "output"), "-AppSource", app,
                "-KeeperSource", keeper, "-OwnerSource", owner,
                "-BootstrapperSource", bootstrapper, "-LegacyBackupSource", legacy]);

            Assert.True(result.ExitCode == 0, result.Error);
            var outer = Path.Combine(_root, "output", "outer", "Generations", "1.13.4");
            var nested = Path.Combine(_root, "output", "nested", "Generations", "1.13.4-legacy");
            Assert.True(File.Exists(Path.Combine(outer, "bundle.json")));
            Assert.True(File.Exists(Path.Combine(nested, "bundle.json")));
            using var outerManifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(outer, "bundle.json")));
            using var nestedManifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(nested, "bundle.json")));
            Assert.Equal("1.13.4", outerManifest.RootElement.GetProperty("releaseId").GetString());
            Assert.Equal("1.13.4-legacy", nestedManifest.RootElement.GetProperty("releaseId").GetString());

            var package = Path.Combine(outer, "LegacyMigration", "package.zip");
            GenerationPackageValidator.ValidateSignature(package, package + ".sig", publicKey);
            var metadata = JsonDocument.Parse(File.ReadAllText(Path.Combine(
                outer, "LegacyMigration", "metadata.json")));
            Assert.Equal("1.13.4-legacy", metadata.RootElement.GetProperty("releaseId").GetString());
            Assert.Equal("LegacyMigration/package.zip", metadata.RootElement.GetProperty("packagePath").GetString());

            var outerFiles = outerManifest.RootElement.GetProperty("files").EnumerateArray()
                .Select(file => file.GetProperty("path").GetString()).ToHashSet();
            Assert.Contains("router-balancing.exe", outerFiles);
            Assert.Contains("router-balancing.runtimeconfig.json", outerFiles);
            Assert.Contains("hostfxr.dll", outerFiles);
            Assert.Contains("LegacyMigration/package.zip.sig", outerFiles);
            Assert.Contains("LegacyBackup/v1.12.4/manifest.json", outerFiles);
            Assert.Contains("LegacyRecovery.ps1", outerFiles);
            Assert.Contains("LegacyRecovery.cmd", outerFiles);

            var backup = JsonDocument.Parse(File.ReadAllText(Path.Combine(
                outer, "LegacyBackup", "v1.12.4", "manifest.json")));
            var collisions = backup.RootElement.GetProperty("allowedRootCollisions").EnumerateArray()
                .Select(item => item.GetString()).ToHashSet();
            Assert.True(collisions.SetEquals(["router-balancing.exe", "router-balancing.runtimeconfig.json", "hostfxr.dll"]));
            GenerationPackageValidator.Validate(outer, "1.13.4", "win-x64");
            GenerationPackageValidator.Validate(nested, "1.13.4-legacy", "win-x64");
        }
        finally
        {
            Environment.SetEnvironmentVariable("UPDATE_SIGNING_KEY", null);
        }
    }

    [Fact]
    public async Task PublishLegacyBridge_BootstrapperManagedAssembly_IsRejected()
    {
        var app = CreatePayload("app", "router-balancing.exe");
        var keeper = CreatePayload("keeper", "RouterBalancing.Keeper.exe");
        var owner = CreatePayload("owner", "RouterBalancing.SocketOwner.exe");
        var bootstrapper = Path.Combine(_root, "bootstrapper");
        Directory.CreateDirectory(bootstrapper);
        File.WriteAllText(Path.Combine(bootstrapper, "router-balancing.exe"), "bootstrapper");
        File.WriteAllText(Path.Combine(bootstrapper, "RouterBalancing.Core.dll"), "must-not-overwrite-legacy");
        using var key = ECDsa.Create();
        Environment.SetEnvironmentVariable("UPDATE_SIGNING_KEY", Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
        try
        {
            var result = await RunPowerShell(["-ReleaseId", "1.13.4", "-PackageId", "v1.13.4",
                "-OutputRoot", Path.Combine(_root, "output"), "-AppSource", app,
                "-KeeperSource", keeper, "-OwnerSource", owner,
                "-BootstrapperSource", bootstrapper, "-LegacyBackupSource", await CreateLegacyBackup()]);

            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("managed", result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(Path.Combine(_root, "output", "outer", "Generations", "1.13.4")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("UPDATE_SIGNING_KEY", null);
        }
    }

    [Fact]
    public async Task PublishLegacyBackup_MissingOrWrongFileVersion_IsRejected()
    {
        var app = CreatePayload("app", "router-balancing.exe");
        var keeper = CreatePayload("keeper", "RouterBalancing.Keeper.exe");
        var owner = CreatePayload("owner", "RouterBalancing.SocketOwner.exe");
        var bootstrapper = Path.Combine(_root, "bootstrapper");
        Directory.CreateDirectory(bootstrapper);
        File.WriteAllText(Path.Combine(bootstrapper, "router-balancing.exe"), "bootstrapper");
        using var key = ECDsa.Create();
        Environment.SetEnvironmentVariable("UPDATE_SIGNING_KEY", Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
        try
        {
            var result = await RunPowerShell(["-ReleaseId", "1.13.4", "-PackageId", "v1.13.4",
                "-OutputRoot", Path.Combine(_root, "output"), "-AppSource", app,
                "-KeeperSource", keeper, "-OwnerSource", owner,
                "-BootstrapperSource", bootstrapper, "-LegacyBackupSource", CreateLegacyBackupWithoutVersion()]);

            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("1.12.4.0", result.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("UPDATE_SIGNING_KEY", null);
        }
    }

    private string CreateLegacyBackupWithoutVersion()
    {
        var path = Path.Combine(_root, "legacy-without-version");
        Directory.CreateDirectory(path);
        foreach (var file in new[] { "router-balancing.exe", "router-balancing.deps.json",
            "router-balancing.runtimeconfig.json", "hostfxr.dll" })
        {
            File.WriteAllText(Path.Combine(path, file), file);
        }
        return path;
    }

    private string CreatePayload(string name, string executable)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, executable), name);
        File.WriteAllText(Path.Combine(path, "hostfxr.dll"), "hostfxr");
        File.WriteAllText(Path.Combine(path, executable.Replace(".exe", ".runtimeconfig.json")), "{}");
        return path;
    }

    private async Task<string> CreateLegacyBackup()
    {
        var path = Path.Combine(_root, "legacy");
        Directory.CreateDirectory(path);
        var released = await LegacyReleasedFixture.EnsureReleasedV1124Async();
        File.Copy(Path.Combine(released, "router-balancing.exe"), Path.Combine(path, "router-balancing.exe"));
        foreach (var file in new[] { "router-balancing.deps.json",
            "router-balancing.runtimeconfig.json", "hostfxr.dll" })
        {
            File.WriteAllText(Path.Combine(path, file), "legacy-" + file);
        }
        return path;
    }

    private static async Task<PowerShellResult> RunPowerShell(IReadOnlyList<string> arguments)
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "scripts", "publish-legacy-bridge.ps1"));
        var start = new ProcessStartInfo
        {
            FileName = "pwsh",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(script);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start pwsh.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new PowerShellResult(process.ExitCode, await outputTask, await errorTask);
    }

    private sealed record PowerShellResult(int ExitCode, string Output, string Error);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
