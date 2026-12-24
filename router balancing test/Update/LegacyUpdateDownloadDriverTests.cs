using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Core.Update;

namespace router_balancing_test.Update;

public sealed class LegacyUpdateDownloadDriverTests
{
    [Fact]
    public async Task PrintCoreVersion_UsesReleasedV1124Binaries()
    {
        using var fixture = new LegacyReleasedFixture();
        var (legacy, driver) = await BuildDriverAsync(fixture);
        var start = fixture.CreateProcess(driver, captureOutput: true);
        AddArguments(start, "--print-core-version");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start download driver.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, await stderr);
        var result = JsonDocument.Parse(await stdout).RootElement;

        var expectedVersion = System.Reflection.AssemblyName.GetAssemblyName(Path.Combine(legacy,
            "RouterBalancing.Core.dll")).Version?.ToString();
        Assert.Equal(expectedVersion, result.GetProperty("coreVersion").GetString());
        Assert.Equal(Sha256(Path.Combine(legacy, "RouterBalancing.Core.dll")), result.GetProperty("coreSha256").GetString());
        Assert.Equal("1.12.4.0", result.GetProperty("currentVersion").GetString());
    }

    [Fact(Explicit = true)]
    public async Task DownloadProductionAsset_UsesReleasedNetworkDownloaderAndValidSignature()
    {
        using var fixture = new LegacyReleasedFixture();
        var download = await DownloadProductionAsync(fixture, "v1.13.6");

        Assert.Equal(572431367, download.Length);
        Assert.Equal("b94a60c5586258eb1aacb5570cc4b4e533eaf85e352397f3945e14dd63b3c37e", download.Sha256);
        Assert.Equal(Path.Combine(fixture.Root, "download-temp", "RouterBalancing_Update",
            "router-balancing-v1.13.6-win.zip"), download.ZipPath);
    }

    internal static async Task<ProductionDownload> DownloadProductionAsync(LegacyReleasedFixture fixture,
        string releaseTag, bool install = false, int? migrationPort = null)
    {
        var (legacy, driver) = await BuildDriverAsync(fixture);
        var temp = Directory.CreateDirectory(Path.Combine(fixture.Root, "download-temp")).FullName;
        var start = fixture.CreateProcess(driver, captureOutput: true);
        start.Environment["TEMP"] = temp;
        start.Environment["TMP"] = temp;
        if (install)
        {
            LegacyReleasedUpdateAcceptanceTests.CopyDirectory(legacy, Path.GetDirectoryName(driver)!);
            AddArguments(start, releaseTag, "--install");
            if (migrationPort is not null)
                start.Environment["ROUTER_BALANCING_LEGACY_MIGRATION_PORT"] = migrationPort.Value.ToString();
        }
        else
        {
            AddArguments(start, releaseTag);
        }
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start production download.");
        fixture.Track(process);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(15));
        Assert.True(process.ExitCode == 0, await stderr);
        var result = JsonDocument.Parse(await stdout).RootElement;
        var zip = result.GetProperty("zipPath").GetString()!;
        var signature = result.GetProperty("signaturePath").GetString()!;
        Assert.Equal(Sha256(Path.Combine(legacy, "RouterBalancing.Core.dll")),
            result.GetProperty("coreSha256").GetString());
        Assert.True(PackageSignatureVerifier.Verify(zip, signature, PackageSignatureVerifier.ReleasePublicKeyBase64));
        return new ProductionDownload(legacy, zip, signature,
            result.GetProperty("length").GetInt64(), result.GetProperty("sha256").GetString()!,
            result.TryGetProperty("installStarted", out var installStarted)
                && installStarted.ValueKind == JsonValueKind.True);
    }

    internal sealed record ProductionDownload(string LegacyBinaries, string ZipPath, string SignaturePath,
        long Length, string Sha256, bool InstallStarted);

    private static async Task<(string Legacy, string Driver)> BuildDriverAsync(LegacyReleasedFixture fixture)
    {
        var legacy = await LegacyReleasedFixture.EnsureReleasedV1124Async();
        var repositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var project = Path.Combine(repositoryRoot, "router balancing test", "Fixtures", "LegacyUpdateDownloadDriver",
            "LegacyUpdateDownloadDriver.csproj");
        var output = Path.Combine(fixture.Root, "legacy install");
        var build = fixture.CreateProcess("dotnet");
        build.WorkingDirectory = repositoryRoot;
        build.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        AddArguments(build, "build", project, "-p:LegacyCoreDirectory=" + legacy,
            "--self-contained", "true", "-r", "win-x64", "--output", output);
        build.RedirectStandardOutput = false;
        build.RedirectStandardError = false;
        using var process = Process.Start(build) ?? throw new InvalidOperationException("Cannot build download driver.");
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
        Assert.True(process.ExitCode == 0, "Released Core download driver must build.");
        return (legacy, Path.Combine(output, "LegacyUpdateDownloadDriver.exe"));
    }

    private static string Sha256(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static void AddArguments(ProcessStartInfo start, params string[] arguments)
    {
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
    }
}
