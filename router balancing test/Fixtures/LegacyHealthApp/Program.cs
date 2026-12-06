using System.Net;
using System.Net.Sockets;
using System.Text;

var state = Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY")
    ?? throw new InvalidOperationException("State directory was not propagated.");
Directory.CreateDirectory(state);
File.WriteAllText(Path.Combine(state, "legacy-state-directory.txt"), Path.GetFullPath(state));
await Task.Delay(2000);
var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
File.WriteAllText(Path.Combine(state, "legacy-health.port"),
    ((IPEndPoint)listener.LocalEndpoint).Port.ToString());
while (true)
{
    using var client = await listener.AcceptTcpClientAsync();
    await using var stream = client.GetStream();
    var request = new byte[4096];
    _ = await stream.ReadAsync(request);
    var body = """{"status":"ok"}"""u8.ToArray();
    await stream.WriteAsync(Encoding.ASCII.GetBytes(
        $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
    await stream.WriteAsync(body);
}
