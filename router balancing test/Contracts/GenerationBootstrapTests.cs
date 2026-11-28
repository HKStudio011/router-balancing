using RouterBalancing.Keeper.Hosting;
using RouterBalancing.SocketOwner.Generations;

namespace router_balancing_test.Contracts;

/// <summary>Kiểm tra bootstrap bí mật giữa Socket Owner và Keeper process.</summary>
public sealed class GenerationBootstrapTests
{
    [Fact]
    public async Task Bootstrap_RoundTripsProtectedMetadataWithoutCommandLineSecrets()
    {
        var generationId = Guid.NewGuid();
        var directory = Directory.CreateTempSubdirectory("keeper-bootstrap-");
        var launch = GenerationProcessSupervisor.CreateLaunch(generationId, directory.FullName);

        Assert.Equal(generationId, launch.GenerationId);
        Assert.Contains(generationId.ToString("N"), launch.PipeName);
        Assert.True(launch.ProcessStartedUtcTicks > 0);
        Assert.True(launch.StartInfo.RedirectStandardInput);
        Assert.False(launch.StartInfo.UseShellExecute);
        Assert.DoesNotContain(launch.StartInfo.ArgumentList, argument => argument.Contains(launch.Capability));

        await using var input = new MemoryStream();
        await GenerationProcessSupervisor.WriteBootstrapAsync(input, launch);
        input.Position = 0;
        var bootstrap = await KeeperBootstrap.ReadAsync(input);

        Assert.Equal(launch.PipeName, bootstrap.PipeName);
        Assert.Equal(launch.GenerationId, bootstrap.GenerationId);
        Assert.Equal(launch.Capability, bootstrap.Capability);
        Assert.Equal(launch.ProcessStartedUtcTicks, bootstrap.ProcessStartedUtcTicks);
        Assert.Equal(32, Convert.FromBase64String(bootstrap.Capability).Length);
    }

    [Fact]
    public async Task Bootstrap_InvalidInput_DoesNotLeakSecretPayload()
    {
        const string secret = "do-not-log-this-capability";
        await using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(secret));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => KeeperBootstrap.ReadAsync(input));
        Assert.DoesNotContain(secret, error.Message);
    }
}
