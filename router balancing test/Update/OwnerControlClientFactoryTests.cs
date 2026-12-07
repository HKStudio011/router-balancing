using System.ComponentModel;
using System.Text.Json;
using router_balancing.Services;

namespace router_balancing_test.Update;

public sealed class OwnerControlClientFactoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-owner-launch-settings-").FullName;
    private readonly string _recordPath;

    public OwnerControlClientFactoryTests()
    {
        _recordPath = Path.Combine(_root, "owner-launch.json");
    }

    [Fact]
    public void ResolveCurrentOwnerExecutable_UsesOwnerWithinPayload()
    {
        var payload = Path.Combine(_root, "payload");
        var owner = Path.Combine(payload, "Owner", "RouterBalancing.SocketOwner.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(owner)!);
        File.WriteAllText(owner, "owner");

        var appBase = Path.Combine(payload, "App") + Path.DirectorySeparatorChar;
        var resolvedRoot = OwnerControlClientFactory.ResolveCurrentPayloadRoot(appBase);
        var resolved = OwnerControlClientFactory.ResolveCurrentOwnerExecutable(resolvedRoot);

        Assert.Equal(payload, resolvedRoot);
        Assert.Equal(owner, resolved);
    }

    [Fact]
    public async Task GetStatusAsync_CamelCaseRecord_UsesOwnerExecutablePath()
    {
        var missingOwner = Path.Combine(_root, "missing-owner.exe");
        await File.WriteAllTextAsync(_recordPath, JsonSerializer.Serialize(new
        {
            ownerExecutablePath = missingOwner,
            generationDirectory = _root,
            packagePath = Path.Combine(_root, "package.zip"),
            signaturePath = Path.Combine(_root, "package.zip.sig"),
            publicKeyBase64 = "public-key",
            port = 5280,
            roleDirectory = Path.Combine(_root, "runtime"),
        }));
        using var factory = new OwnerControlClientFactory(_recordPath);

        await Assert.ThrowsAsync<Win32Exception>(() => factory.GetStatusAsync());
    }

    [Fact]
    public async Task GetStatusAsync_InvalidRecord_FailsBeforeProcessStart()
    {
        await File.WriteAllTextAsync(_recordPath, "{}");
        using var factory = new OwnerControlClientFactory(_recordPath);

        await Assert.ThrowsAsync<InvalidDataException>(() => factory.GetStatusAsync());
    }

    [Fact]
    public async Task GetStatusAsync_RelativeOwnerPath_FailsBeforeProcessStart()
    {
        await File.WriteAllTextAsync(_recordPath, JsonSerializer.Serialize(new
        {
            ownerExecutablePath = "owner.exe",
            generationDirectory = _root,
            packagePath = Path.Combine(_root, "package.zip"),
            signaturePath = Path.Combine(_root, "package.zip.sig"),
            publicKeyBase64 = "public-key",
            port = 5280,
            roleDirectory = Path.Combine(_root, "runtime"),
        }));
        using var factory = new OwnerControlClientFactory(_recordPath);

        await Assert.ThrowsAsync<InvalidDataException>(() => factory.GetStatusAsync());
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
