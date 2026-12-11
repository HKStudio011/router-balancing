using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace RouterBalancing.Contracts.Readiness;

/// <summary>Đọc DOM thật của WebView2 qua Chrome DevTools Protocol để kiểm UI/Owner-control readiness.</summary>
public static class LegacyAppReadiness
{
    private const string DashboardStatusExpression = "(() => { const dedicated = document.getElementById('dashboard-proxy-status'); if (dedicated) return dedicated.textContent.trim(); const title = Array.from(document.querySelectorAll('h1')).find(element => ['Dashboard', 'Bảng điều khiển'].includes(element.textContent.trim())); const status = title?.nextElementSibling?.querySelector('.mt-1.text-lg.font-medium'); return status?.textContent.trim() ?? ''; })()";

    /// <summary>Bật CDP trên một cổng loopback riêng cho process App sắp start.</summary>
    public static void ConfigureForProcessStart(ProcessStartInfo start, int debugPort)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (debugPort is <= 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(debugPort));
        var argument = $"--remote-debugging-port={debugPort}";
        const string name = "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS";
        // Windows ShellExecute không cho phép custom environment; CreateProcess là bắt buộc
        // để WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS thật sự đến được WebView2.
        start.UseShellExecute = false;
        start.Environment[name] = start.Environment.TryGetValue(name, out var existing)
            && !string.IsNullOrEmpty(existing)
            ? existing.TrimEnd() + " " + argument
            : argument;
    }

    /// <summary>Chờ Dashboard hiển thị Running; trạng thái này cũng yêu cầu Owner-control status thành công.</summary>
    public static async Task<LegacyAppReadinessResult> WaitForDashboardAsync(int debugPort,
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
                    lastBody = await EvaluateAsync(pageWebSocketUrl, DashboardStatusExpression, token);
                    if (IsDashboardReady(lastBody))
                        return new LegacyAppReadinessResult(lastBody, pageWebSocketUrl);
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
        {
            // DOM có thể chứa prompt/response trong expanded request modal; chỉ ghi lỗi transport,
            // không đưa raw status/DOM vào outcome hoặc recovery logs.
            throw new TimeoutException(
                $"Dashboard was not ready within {timeout}. Last error: {lastError?.Message}.",
                lastError);
        }
    }

    /// <summary>Chỉ chấp nhận exact trimmed text từ dedicated Dashboard status element.</summary>
    public static bool IsDashboardReady(string? statusText)
    {
        if (string.IsNullOrWhiteSpace(statusText)) return false;
        var status = statusText.Trim();
        return status.Equals("Running", StringComparison.Ordinal)
            || status.Equals("Đang chạy", StringComparison.Ordinal);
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

/// <summary>DOM và page target đã chứng minh được, không chứa request/response body.</summary>
public sealed record LegacyAppReadinessResult(string BodyText, string PageWebSocketUrl);
