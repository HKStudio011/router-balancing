using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using RouterBalancing.LegacyMigrationBootstrap;

namespace router_balancing_test.Update;

[SupportedOSPlatform("windows")]
public sealed class LegacyProcessReadinessTests
{
    [Fact]
    public async Task WaitAsync_ProcessWithOwnedHealthEndpoint_Returns()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var responseTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var request = new byte[4096];
            _ = await stream.ReadAsync(request);
            var body = """{"status":"ok"}"""u8.ToArray();
            var headers = System.Text.Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers);
            await stream.WriteAsync(body);
        });
        using var process = Process.GetCurrentProcess();
        try
        {
            Assert.Contains(port, LegacyProcessReadiness.GetListeningPorts(process.Id));
            await LegacyProcessReadiness.WaitAsync(process, TimeSpan.FromSeconds(2), CancellationToken.None);
            await responseTask.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            listener.Stop();
        }
    }
}
