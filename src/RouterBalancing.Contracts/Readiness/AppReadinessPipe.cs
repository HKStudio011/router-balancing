using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RouterBalancing.Contracts.Readiness;

/// <summary>Thông tin pipe một lần do launcher tạo cho một App process cụ thể.</summary>
public sealed record AppReadinessLaunch(string PipeName, string Nonce)
{
    /// <summary>Tạo pipe name và nonce 256-bit mới, không dùng lại giữa các lần start.</summary>
    public static AppReadinessLaunch Create() => new(
        "RouterBalancing.Readiness." + Guid.NewGuid().ToString("N"),
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant());
}

/// <summary>ACK không nhạy cảm sau Dashboard render; không chứa DOM, settings hoặc request body.</summary>
public sealed record AppReadinessAcknowledgement(
    int ProcessId, long ProcessStartedUtcTicks, string Nonce, string Status);

/// <summary>Handshake current-user-only sau Dashboard render, không mở TCP/CDP listener.</summary>
public static class AppReadinessPipe
{
    private const string PipeEnvironment = "ROUTER_BALANCING_READINESS_PIPE";
    private const string NonceEnvironment = "ROUTER_BALANCING_READINESS_NONCE";
    private const int MaximumPayloadBytes = 16 * 1024;

    /// <summary>Truyền pipe identity cho App và bắt buộc CreateProcess để environment có hiệu lực.</summary>
    public static void ConfigureForProcessStart(ProcessStartInfo start, AppReadinessLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(start);
        Validate(launch);
        start.UseShellExecute = false;
        const string webViewArguments = "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS";
        if (start.Environment.TryGetValue(webViewArguments, out var existingArguments)
            && !string.IsNullOrWhiteSpace(existingArguments))
        {
            var preserved = existingArguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(argument => !argument.StartsWith("--remote-debugging-", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (preserved.Length > 0) start.Environment[webViewArguments] = string.Join(' ', preserved);
            else start.Environment.Remove(webViewArguments);
        }
        start.Environment[PipeEnvironment] = launch.PipeName;
        start.Environment[NonceEnvironment] = launch.Nonce;
    }

    /// <summary>Publish từ cấu hình environment; normal App start không có cấu hình là no-op.</summary>
    [SupportedOSPlatform("windows")]
    public static Task PublishAsync(Process process, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var pipeName = Environment.GetEnvironmentVariable(PipeEnvironment);
        var nonce = Environment.GetEnvironmentVariable(NonceEnvironment);
        if (pipeName is null && nonce is null) return Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(nonce))
            throw new InvalidOperationException("Readiness pipe configuration is incomplete.");
        return PublishAsync(new AppReadinessLaunch(pipeName, nonce), process, timeout, cancellationToken);
    }

    /// <summary>Chờ một client, gửi một ACK rồi đóng server vĩnh viễn.</summary>
    [SupportedOSPlatform("windows")]
    public static async Task PublishAsync(AppReadinessLaunch launch, Process process,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        Validate(launch);
        ArgumentNullException.ThrowIfNull(process);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            using var server = CreateServer(launch.PipeName);
            await server.WaitForConnectionAsync(timeoutSource.Token);
            var acknowledgement = new AppReadinessAcknowledgement(process.Id,
                process.StartTime.ToUniversalTime().Ticks, launch.Nonce, "Running");
            var payload = JsonSerializer.SerializeToUtf8Bytes(acknowledgement);
            var length = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, payload.Length);
            await server.WriteAsync(length, timeoutSource.Token);
            await server.WriteAsync(payload, timeoutSource.Token);
            await server.FlushAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
        {
            throw new TimeoutException($"Dashboard readiness client did not connect within {timeout}.");
        }
    }

    /// <summary>Chờ và validate ACK đúng nonce, PID, start-time và trạng thái Running.</summary>
    [SupportedOSPlatform("windows")]
    public static async Task<AppReadinessAcknowledgement> WaitForAcknowledgementAsync(
        AppReadinessLaunch launch, Process process, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        Validate(launch);
        ArgumentNullException.ThrowIfNull(process);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var token = timeoutSource.Token;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (process.HasExited)
                    throw new InvalidOperationException("Application exited before Dashboard readiness.");
                using var client = new NamedPipeClientStream(".", launch.PipeName,
                    PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await client.ConnectAsync(250, token);
                }
                catch (TimeoutException)
                {
                    continue;
                }
                catch (IOException)
                {
                    await Task.Delay(50, token);
                    continue;
                }

                var acknowledgement = await ReadAcknowledgementAsync(client, token);
                ValidateAcknowledgement(launch, process, acknowledgement);
                if (process.HasExited)
                    throw new InvalidOperationException("Application exited after Dashboard readiness.");
                return acknowledgement;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
        {
            throw new TimeoutException($"Dashboard readiness was not acknowledged within {timeout}.");
        }
    }

    private static NamedPipeServerStream CreateServer(string pipeName) => new(pipeName,
        PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static async Task<AppReadinessAcknowledgement> ReadAcknowledgementAsync(
        Stream stream, CancellationToken cancellationToken)
    {
        try
        {
            var lengthBuffer = new byte[4];
            await stream.ReadExactlyAsync(lengthBuffer, cancellationToken);
            var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBuffer);
            if (length is <= 0 or > MaximumPayloadBytes)
                throw new InvalidDataException("Readiness acknowledgement length is invalid.");
            var payload = new byte[length];
            await stream.ReadExactlyAsync(payload, cancellationToken);
            return JsonSerializer.Deserialize<AppReadinessAcknowledgement>(payload)
                ?? throw new InvalidDataException("Readiness acknowledgement is empty.");
        }
        catch (Exception ex) when (ex is EndOfStreamException or JsonException)
        {
            throw new InvalidDataException("Readiness acknowledgement is malformed.", ex);
        }
    }

    private static void ValidateAcknowledgement(AppReadinessLaunch launch, Process process,
        AppReadinessAcknowledgement acknowledgement)
    {
        if (acknowledgement.ProcessId != process.Id
            || acknowledgement.ProcessStartedUtcTicks != process.StartTime.ToUniversalTime().Ticks)
            throw new InvalidDataException("Readiness acknowledgement belongs to a different process.");
        if (!CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(launch.Nonce), Encoding.UTF8.GetBytes(acknowledgement.Nonce)))
            throw new InvalidDataException("Readiness acknowledgement nonce does not match.");
        if (!string.Equals(acknowledgement.Status, "Running", StringComparison.Ordinal))
            throw new InvalidDataException("Readiness acknowledgement does not report Running.");
    }

    private static void Validate(AppReadinessLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        if (string.IsNullOrWhiteSpace(launch.PipeName)) throw new ArgumentException("Pipe name is required.");
        if (string.IsNullOrWhiteSpace(launch.Nonce)) throw new ArgumentException("Readiness nonce is required.");
    }
}
