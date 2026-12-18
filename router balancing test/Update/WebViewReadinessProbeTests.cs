using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace router_balancing_test.Update;

public sealed class WebViewReadinessProbeTests
{
    [Theory]
    [InlineData("Running")]
    [InlineData("Đang chạy")]
    public void IsDashboardReady_AcceptsReadyLocalizedDashboard(string bodyText)
    {
        Assert.True(WebViewReadinessProbe.IsDashboardReady(bodyText));
    }

    [Theory]
    [InlineData("Loading...")]
    [InlineData("Stopped")]
    [InlineData("Đã dừng")]
    [InlineData("Dashboard\nStatus\nStopped\nLive Trace\nrunning\nhttp://127.0.0.1:5280/v1")]
    public void IsDashboardReady_RejectsLoadingStoppedOrUnrelatedRunningText(string bodyText)
    {
        Assert.False(WebViewReadinessProbe.IsDashboardReady(bodyText));
    }

    [Fact]
    public void ConfigureForProcessStart_MissingWebViewArguments_AddsDebugPort()
    {
        var start = new System.Diagnostics.ProcessStartInfo();

        WebViewReadinessProbe.ConfigureForProcessStart(start, 54321);

        Assert.Equal("--remote-debugging-port=54321",
            start.Environment["WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"]);
    }

    [Fact]
    public void ConfigureForProcessStart_ShellExecute_DisablesShellForEnvironmentPropagation()
    {
        var start = new System.Diagnostics.ProcessStartInfo { UseShellExecute = true };

        WebViewReadinessProbe.ConfigureForProcessStart(start, 54321);

        Assert.False(start.UseShellExecute);
    }

    [Fact]
    public void ConfigureForProcessStart_PreservesExistingWebViewArguments()
    {
        var start = new System.Diagnostics.ProcessStartInfo();
        start.Environment["WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"] = "--disable-features=msSmartScreen";

        WebViewReadinessProbe.ConfigureForProcessStart(start, 54321);

        Assert.Equal("--disable-features=msSmartScreen --remote-debugging-port=54321",
            start.Environment["WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"]);
    }

    [Fact]
    public async Task WaitForDashboardAsync_ReadsDomThroughDevToolsProtocol()
    {
        using var server = new FakeCdpServer("Running");

        var result = await WebViewReadinessProbe.WaitForDashboardAsync(server.Port,
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal("Running", result.BodyText);
        Assert.Equal(server.WebSocketDebuggerUrl, result.PageWebSocketUrl);
    }

    [Fact]
    public async Task WaitForDashboardAsync_RetriesHttpClientTimeout()
    {
        using var server = new FakeCdpServer("Running",
            firstRequestDelay: TimeSpan.FromMilliseconds(2500));

        var result = await WebViewReadinessProbe.WaitForDashboardAsync(server.Port,
            TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal("Running", result.BodyText);
    }

    [Fact]
    public async Task WaitForDashboardAsync_Timeout_DoesNotIncludeSensitiveContent()
    {
        using var server = new FakeCdpServer("Stopped\nsecret-prompt-and-response");

        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            WebViewReadinessProbe.WaitForDashboardAsync(server.Port,
                TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));

        Assert.Contains("Dashboard was not ready", error.Message);
        Assert.DoesNotContain("secret-prompt-and-response", error.Message);
    }

    [Fact]
    public async Task WaitForDashboardAsync_CallerCancellation_PropagatesCancellation()
    {
        for (var attempt = 0; attempt < 25; attempt++)
        {
            using var server = new FakeCdpServer("Stopped");
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                WebViewReadinessProbe.WaitForDashboardAsync(server.Port,
                    TimeSpan.FromSeconds(30), cancellation.Token));
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class FakeCdpServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly string _bodyText;
        private readonly TimeSpan? _firstRequestDelay;
        private readonly Task _serveTask;
        private int _jsonListRequests;

        public FakeCdpServer(string bodyText, TimeSpan? firstRequestDelay = null)
        {
            _bodyText = bodyText;
            _firstRequestDelay = firstRequestDelay;
            Port = FreePort();
            WebSocketDebuggerUrl = $"ws://127.0.0.1:{Port}/devtools/page/1";
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _serveTask = Task.Run(ServeAsync);
        }

        public int Port { get; }
        public string WebSocketDebuggerUrl { get; }

        private async Task ServeAsync()
        {
            try
            {
                while (_listener.IsListening)
                {
                    var context = await _listener.GetContextAsync();
                    if (context.Request.Url?.AbsolutePath == "/json/list")
                    {
                        try
                        {
                            if (Interlocked.Increment(ref _jsonListRequests) == 1 && _firstRequestDelay is { } delay)
                                await Task.Delay(delay);
                            var payload = JsonSerializer.SerializeToUtf8Bytes(new[]
                            {
                                new { type = "page", webSocketDebuggerUrl = WebSocketDebuggerUrl },
                            });
                            context.Response.ContentType = "application/json";
                            await context.Response.OutputStream.WriteAsync(payload);
                            context.Response.Close();
                        }
                        catch (Exception ex) when (ex is IOException or HttpListenerException)
                        {
                            // Client đầu timeout và đóng socket; request retry sau đó vẫn phải được phục vụ.
                        }
                        continue;
                    }
                    if (context.Request.IsWebSocketRequest)
                    {
                        var webSocket = (await context.AcceptWebSocketAsync(null)).WebSocket;
                        var request = await ReceiveTextAsync(webSocket);
                        var id = JsonDocument.Parse(request).RootElement.GetProperty("id").GetInt32();
                        var response = JsonSerializer.SerializeToUtf8Bytes(new
                        {
                            id,
                            result = new
                            {
                                result = new { type = "string", value = _bodyText },
                            },
                        });
                        await webSocket.SendAsync(response, WebSocketMessageType.Text, true, CancellationToken.None);
                        await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
                    }
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                // Test server stopped by Dispose after the probe completed.
            }
            catch (ArgumentException) when (!_listener.IsListening)
            {
                // HttpListener.GetContextAsync cũng có thể báo invalid handle sau khi Dispose đóng listener.
            }
        }

        private static async Task<string> ReceiveTextAsync(WebSocket webSocket)
        {
            using var content = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                var result = await webSocket.ReceiveAsync(buffer, CancellationToken.None);
                content.Write(buffer, 0, result.Count);
                if (result.EndOfMessage) break;
            }
            return Encoding.UTF8.GetString(content.ToArray());
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
            try { _serveTask.GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException
                or WebSocketException or IOException) { }
        }
    }
}
