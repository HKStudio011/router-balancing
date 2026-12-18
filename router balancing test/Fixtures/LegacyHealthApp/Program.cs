using System.Net;
using System.Net.WebSockets;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var state = Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY")
    ?? throw new InvalidOperationException("State directory was not propagated.");
Directory.CreateDirectory(state);
File.WriteAllText(Path.Combine(state, "legacy-state-directory.txt"), Path.GetFullPath(state));
var debugArguments = Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS") ?? string.Empty;
File.WriteAllText(Path.Combine(state, "legacy-webview-arguments.txt"), debugArguments);
if (Environment.GetEnvironmentVariable("ROUTER_BALANCING_TEST_READINESS_ONLY") == "true")
{
    await Task.Delay(200);
    await PublishReadinessAsync();
    await Task.Delay(Timeout.InfiniteTimeSpan);
}
await Task.Delay(2000);

var debugPortMatch = Regex.Match(debugArguments, @"--remote-debugging-port=(\d+)");
var requestedPort = debugPortMatch.Success ? int.Parse(debugPortMatch.Groups[1].Value) : 0;
var builder = WebApplication.CreateSlimBuilder();
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, requestedPort));
builder.Logging.ClearProviders();
var app = builder.Build();
app.UseWebSockets();
app.MapGet("/health", () => Results.Json(new { status = "ok" }));
app.MapGet("/json/list", (HttpContext context) => Results.Json(new[]
{
    new { type = "page", webSocketDebuggerUrl = $"ws://{context.Request.Host}/ws" },
}));
app.Map("/ws", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    var request = new byte[4096];
    _ = await socket.ReceiveAsync(request, CancellationToken.None);
    if (Environment.GetEnvironmentVariable("ROUTER_BALANCING_TEST_CDP_HANG") == "true")
    {
        File.WriteAllText(Path.Combine(state, "legacy-cdp-hang.entered"), "true");
        await Task.Delay(Timeout.InfiniteTimeSpan);
    }
    var body = Environment.GetEnvironmentVariable("ROUTER_BALANCING_TEST_DASHBOARD_BODY") ?? "Running";
    File.WriteAllText(Path.Combine(state, "legacy-dashboard-status.txt"), body);
    var response = JsonSerializer.SerializeToUtf8Bytes(new
    {
        id = 1,
        result = new { result = new { value = body } },
    });
    await socket.SendAsync(response, WebSocketMessageType.Text, true, CancellationToken.None);
    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
});
await app.StartAsync();
File.WriteAllText(Path.Combine(state, "legacy-health.port"),
    app.Urls.Select(url => new Uri(url).Port).First().ToString());
File.WriteAllText(Path.Combine(state, "legacy-health.pid"), Environment.ProcessId.ToString());
if (Environment.GetEnvironmentVariable("ROUTER_BALANCING_TEST_BACKEND_ROOT") is { Length: > 0 } backendRoot)
{
    StartBackend(backendRoot, "Owner", "RouterBalancing.SocketOwner.exe", state);
    StartBackend(backendRoot, "Keeper", "RouterBalancing.Keeper.exe", state);
    if (Environment.GetEnvironmentVariable("ROUTER_BALANCING_READINESS_PIPE") is not null)
        await PublishReadinessAsync();
}
await app.WaitForShutdownAsync();

static void StartBackend(string root, string role, string executable, string parentState)
{
    var roleDirectory = Path.Combine(root, role);
    var roleState = Path.Combine(parentState, role);
    var start = new System.Diagnostics.ProcessStartInfo
    {
        FileName = Path.Combine(roleDirectory, executable),
        WorkingDirectory = roleDirectory,
        UseShellExecute = false,
    };
    start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = roleState;
    start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"] = roleState;
    start.Environment.Remove("ROUTER_BALANCING_TEST_BACKEND_ROOT");
    start.Environment.Remove("ROUTER_BALANCING_TEST_READINESS_ONLY");
    start.Environment.Remove("ROUTER_BALANCING_READINESS_PIPE");
    start.Environment.Remove("ROUTER_BALANCING_READINESS_NONCE");
    using var process = System.Diagnostics.Process.Start(start)
        ?? throw new InvalidOperationException($"Cannot start {role} fixture.");
}

static async Task PublishReadinessAsync()
{
    var pipeName = Environment.GetEnvironmentVariable("ROUTER_BALANCING_READINESS_PIPE")
        ?? throw new InvalidOperationException("Readiness pipe name was not propagated.");
    var nonce = Environment.GetEnvironmentVariable("ROUTER_BALANCING_READINESS_NONCE")
        ?? throw new InvalidOperationException("Readiness nonce was not propagated.");
    using var process = System.Diagnostics.Process.GetCurrentProcess();
    using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    await server.WaitForConnectionAsync();
    var payload = JsonSerializer.SerializeToUtf8Bytes(new
    {
        ProcessId = process.Id,
        ProcessStartedUtcTicks = process.StartTime.ToUniversalTime().Ticks,
        Nonce = nonce,
        Status = "Running",
    });
    using var writer = new BinaryWriter(server, Encoding.UTF8, leaveOpen: true);
    writer.Write(payload.Length);
    writer.Write(payload);
    writer.Flush();
}
