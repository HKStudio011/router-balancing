using RouterBalancing.SocketOwner.ControlPlane;

namespace router_balancing_test.SocketOwner;

/// <summary>Kiểm tra role connection records và owner-epoch lifecycle.</summary>
public sealed class OwnerRoleBootstrapTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("owner-roles-").FullName;
    private readonly OwnerRoleBootstrap _bootstrap;

    public OwnerRoleBootstrapTests() => _bootstrap = new OwnerRoleBootstrap(_directory);

    [Fact]
    public async Task IssueAndReadRoleRecord_UsesDpapiAndPreservesMetadata()
    {
        var issued = await _bootstrap.IssueAsync(OwnerRole.Ui, "owner-pipe");
        var raw = await File.ReadAllTextAsync(Path.Combine(_directory, "ui-owner.json"));

        Assert.DoesNotContain(issued.Capability, raw);
        var restored = await _bootstrap.ReadAsync(OwnerRole.Ui, issued.OwnerEpoch);
        Assert.Equal(issued.OwnerEpoch, restored.OwnerEpoch);
        Assert.Equal(issued.Capability, restored.Capability);
        Assert.Equal("owner-pipe", restored.PipeName);

        var updater = await _bootstrap.IssueAsync(OwnerRole.Updater, "owner-pipe");
        Assert.Equal(issued.OwnerEpoch, updater.OwnerEpoch);
        Assert.NotEqual(issued.Capability, updater.Capability);
    }

    [Fact]
    public async Task ReadRoleRecord_WrongEpoch_ThrowsWithoutLeakingCapability()
    {
        var issued = await _bootstrap.IssueAsync(OwnerRole.Ui, "owner-pipe");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            _bootstrap.ReadAsync(OwnerRole.Ui, Guid.NewGuid()));
        Assert.DoesNotContain(issued.Capability, error.Message);
    }

    [Fact]
    public async Task RotateAsync_InvalidatesPreviousEpochAndIssuesNewCapability()
    {
        var original = await _bootstrap.IssueAsync(OwnerRole.Ui, "owner-pipe");
        var rotatedEpoch = await _bootstrap.RotateAsync();
        var rotated = await _bootstrap.ReadAsync(OwnerRole.Ui, rotatedEpoch);

        Assert.NotEqual(original.OwnerEpoch, rotatedEpoch);
        Assert.NotEqual(original.Capability, rotated.Capability);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _bootstrap.ReadAsync(OwnerRole.Ui, original.OwnerEpoch));
    }

    [Fact]
    public async Task RotateAsync_MalformedRoleRecord_AllowsFreshEpochAndRole()
    {
        await _bootstrap.IssueAsync(OwnerRole.Ui, "old-pipe");
        await File.WriteAllTextAsync(Path.Combine(_directory, "ui-owner.json"), "{broken");

        var epoch = await _bootstrap.RotateAsync();
        var recreated = await _bootstrap.IssueAsync(OwnerRole.Ui, "new-pipe");

        Assert.Equal(epoch, recreated.OwnerEpoch);
        Assert.Equal("new-pipe", recreated.PipeName);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
