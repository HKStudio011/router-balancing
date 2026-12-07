using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace router_balancing_test.Update;

/// <summary>Đọc DOM thật của WebView2 qua Chrome DevTools Protocol để kiểm UI readiness.</summary>
internal static class WebViewReadinessProbe
{
    public static void ConfigureForProcessStart(ProcessStartInfo start, int debugPort)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (debugPort is <= 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(debugPort));
        var argument = $"--remote-debugging-port={debugPort}";
        const string name = "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS";
        start.Environment[name] = start.Environment.TryGetValue(name, out var existing)
            && !string.IsNullOrEmpty(existing)
            ? existing.TrimEnd() + " " + argument
            : argument;
    }

    public static async Task<WebViewReadinessResult> WaitForDashboardAsync(int debugPort,
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (debugPort is <= 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(debugPort));
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var token = timeoutSource.Token;
        Exception? lastError = null;
        string? lastBody = null;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var pageWebSocketUrl = await GetPageWebSocketUrlAsync(debugPort, token);
                    lastBody = await EvaluateAsync(pageWebSocketUrl,
                        "document.body ? document.body.innerText : ''", token);
                    if (IsDashboardReady(lastBody))
                        return new WebViewReadinessResult(lastBody, pageWebSocketUrl);
                }
                catch (Exception ex) when (ex is HttpRequestException or WebSocketException
                    or JsonException or InvalidOperationException or TaskCanceledException)
                {
                    lastError = ex;
                    // WebView/CDP chưa sẵn sàng; chỉ retry tới deadline chung.
                }
                await Task.Delay(TimeSpan.FromMilliseconds(200), token);
            }
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Dashboard was not ready within {timeout}. Last error: {lastError?.Message}. Last body: {lastBody}",
                lastError);
        }
    }

    internal static bool IsDashboardReady(string? bodyText)
    {
        if (string.IsNullOrWhiteSpace(bodyText)) return false;
        var hasTitle = bodyText.Contains("Dashboard", StringComparison.OrdinalIgnoreCase)
            || bodyText.Contains("Bảng điều khiển", StringComparison.OrdinalIgnoreCase);
        var hasRunning = bodyText.Contains("Running", StringComparison.OrdinalIgnoreCase)
            || bodyText.Contains("Đang chạy", StringComparison.OrdinalIgnoreCase);
        var hasLoading = bodyText.Contains("Loading...", StringComparison.OrdinalIgnoreCase)
            || bodyText.Contains("Đang tải", StringComparison.OrdinalIgnoreCase);
        return hasTitle && hasRunning && !hasLoading;
    }

    private static async Task<string> GetPageWebSocketUrlAsync(int debugPort, CancellationToken cancellationToken)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        using var response = await client.GetAsync($"http://127.0.0.1:{debugPort}/json/list", cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        foreach (var target in document.RootElement.EnumerateArray())
        {
            if (target.TryGetProperty("type", out var type) && type.GetString() == "page"
                && target.TryGetProperty("webSocketDebuggerUrl", out var url)
                && !string.IsNullOrWhiteSpace(url.GetString()))
            {
                return url.GetString()!;
            }
        }
        throw new InvalidOperationException("No WebView page target is available.");
    }

    private static async Task<string> EvaluateAsync(string pageWebSocketUrl, string expression,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(pageWebSocketUrl);
        ArgumentException.ThrowIfNullOrEmpty(expression);
        using var webSocket = new ClientWebSocket();
        await webSocket.ConnectAsync(new Uri(pageWebSocketUrl), cancellationToken);
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = 1,
            method = "Runtime.evaluate",
            @params = new { expression, returnByValue = true },
        });
        await webSocket.SendAsync(request, WebSocketMessageType.Text, true, cancellationToken);
        using var content = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var result = await webSocket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException("DevTools closed before evaluation completed.");
            content.Write(buffer, 0, result.Count);
            if (content.Length > 1024 * 1024)
                throw new InvalidOperationException("DevTools evaluation response is too large.");
            if (!result.EndOfMessage) continue;

            using var document = JsonDocument.Parse(content.ToArray());
            content.SetLength(0);
            if (!document.RootElement.TryGetProperty("id", out var id) || id.GetInt32() != 1) continue;
            if (document.RootElement.TryGetProperty("result", out var payload)
                && payload.TryGetProperty("result", out var evaluation)
                && evaluation.TryGetProperty("value", out var value))
            {
                var text = value.GetString() ?? string.Empty;
                await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cancellationToken);
                return text;
            }
            throw new InvalidOperationException("DevTools evaluation failed.");
        }
    }
}

internal sealed record WebViewReadinessResult(string BodyText, string PageWebSocketUrl);
