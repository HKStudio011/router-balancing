using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Keeper.V1;

namespace router_balancing_test.Contracts;

public sealed class GenerationReconnectTests
{
    [Fact]
    public async Task Reconnect_RoundTripsProtectedMetadataWithoutCommandLineSecrets()
    {
        var generationId = Guid.NewGuid();
        var expected = new GenerationBootstrap("pipe-" + generationId.ToString("N"), generationId,
            Convert.ToBase64String(new byte[32]), DateTime.UtcNow.Ticks, ReleaseId: "1.14.0");
        await using var stream = new MemoryStream();

        await GenerationReconnect.WriteAsync(stream, expected);
        stream.Position = 0;
        var actual = await GenerationReconnect.ReadAsync(stream);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task Reconnect_InvalidCapability_FailsClosed()
    {
        var generationId = Guid.NewGuid();
        var json = $"{{\"PipeName\":\"pipe-{generationId.ToString("N")}\",\"GenerationId\":\"{generationId}\",\"Capability\":\"bad\",\"ProcessStartedUtcTicks\":1}}";
        await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));

        await Assert.ThrowsAsync<InvalidDataException>(() => GenerationReconnect.ReadAsync(stream));
    }
}
