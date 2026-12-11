using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using RouterBalancing.Contracts.Readiness;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Real process runner; output được relay mà không chờ EOF từ cây Owner/Keeper.</summary>
public sealed class SystemMigrationProcessRunner : IMigrationProcessRunner
{
    public async Task<int> RunAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        // Migration Owner/Keeper sống lâu hơn updater; redirect ở đây giữ reader threads
        // chờ descendants và làm bootstrapper chậm thoát. Các operation khác vẫn capture logs.
        var captureOutput = !startInfo.ArgumentList.Contains("--migrate-legacy");
        startInfo.RedirectStandardOutput = captureOutput;
        startInfo.RedirectStandardError = captureOutput;
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data is not null) lock (stdout) stdout.AppendLine(args.Data);
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not null) lock (stderr) stderr.AppendLine(args.Data);
        };
        if (!process.Start()) throw new InvalidOperationException("Migration process could not be started.");
        if (captureOutput)
        {
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        while (!process.HasExited) await Task.Delay(50, cancellationToken);
        // HasExited không đảm bảo OutputDataReceived/ErrorDataReceived đã flush xong.
        // WaitForExit đồng bộ sau exit là flush boundary của .NET cho async output events.
        process.WaitForExit();

        string output = string.Empty;
        string error = string.Empty;
        if (captureOutput)
        {
            lock (stdout) output = stdout.ToString();
            lock (stderr) error = stderr.ToString();
        }
        if (RuntimeDirectory(startInfo) is { Length: > 0 } stateDirectory)
        {
            Directory.CreateDirectory(stateDirectory);
            await File.AppendAllTextAsync(Path.Combine(stateDirectory, "legacy-updater.log"),
                $"ExitCode={process.ExitCode}\nSTDOUT\n{output}\nSTDERR\n{error}\n", cancellationToken);
        }
        Console.Write(output);
        Console.Error.Write(error);
        return process.ExitCode;
    }

    public Task<int> StartAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        TraceStart(startInfo, "ValidateStarted");
        ValidateWindowsExecutable(startInfo.FileName);
        TraceStart(startInfo, "ValidateCompleted");
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Application process could not be started.");
        TraceStart(startInfo, $"ProcessStarted={process.Id}");
        var processId = process.Id;
        TraceStart(startInfo, "ReturningProcessId");
        return Task.FromResult(processId);
    }

    /// <inheritdoc />
    [SupportedOSPlatform("windows")]
    public Task<int> StartAppAndWaitAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken) =>
        StartAndWaitAsync(startInfo, cancellationToken, namedPipeReadiness: true);

    /// <inheritdoc />
    [SupportedOSPlatform("windows")]
    public Task<int> StartLegacyAndWaitAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken) =>
        StartAndWaitAsync(startInfo, cancellationToken, namedPipeReadiness: false);

    [SupportedOSPlatform("windows")]
    private static async Task<int> StartAndWaitAsync(ProcessStartInfo startInfo,
        CancellationToken cancellationToken, bool namedPipeReadiness)
    {
        TraceStart(startInfo, "LegacyValidateStarted");
        ValidateWindowsExecutable(startInfo.FileName);
        AppReadinessLaunch? readiness = null;
        var debugPort = 0;
        if (namedPipeReadiness)
        {
            readiness = AppReadinessLaunch.Create();
            AppReadinessPipe.ConfigureForProcessStart(startInfo, readiness);
        }
        else
        {
            // Released v1.12.4 không có named-pipe ACK; compatibility path này vẫn mở
            // cho tới khi legacy-readiness spike kết luận phương án không TCP.
            debugPort = FreePort();
            LegacyAppReadiness.ConfigureForProcessStart(startInfo, debugPort);
        }
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Legacy App process could not be started.");
        try
        {
            if (namedPipeReadiness)
            {
                // App mới có Owner riêng; ACK đã chứng minh UI render sau Owner-control status,
                // không được đòi /health trên chính UI PID như legacy in-process App.
                await AppReadinessPipe.WaitForAcknowledgementAsync(
                    readiness!, process, TimeSpan.FromSeconds(60), cancellationToken);
            }
            else
            {
                await Task.WhenAll(
                    LegacyProcessReadiness.WaitAsync(process, TimeSpan.FromSeconds(60), cancellationToken),
                    LegacyAppReadiness.WaitForDashboardAsync(debugPort, TimeSpan.FromSeconds(60), cancellationToken));
            }
            TraceStart(startInfo, $"LegacyHealthy={process.Id}");
            return process.Id;
        }
        catch
        {
            // Giữ đúng Process instance thay vì resolve PID mới, tránh kill process trùng PID sau exit.
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            }
            throw;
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

    private static string? RuntimeDirectory(ProcessStartInfo startInfo) =>
        startInfo.Environment.TryGetValue("ROUTER_BALANCING_RUNTIME_DIRECTORY", out var runtime)
            && !string.IsNullOrEmpty(runtime)
            ? runtime
            : startInfo.Environment.TryGetValue("ROUTER_BALANCING_DATA_DIRECTORY", out var data) ? data : null;

    private static void TraceStart(ProcessStartInfo startInfo, string stage)
    {
        try
        {
            if (RuntimeDirectory(startInfo) is not { Length: > 0 } stateDirectory) return;
            Directory.CreateDirectory(stateDirectory);
            File.AppendAllText(Path.Combine(stateDirectory, "legacy-process-trace.log"),
                $"{DateTime.UtcNow:O} {stage}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Trace không được thay đổi process-start outcome.
        }
    }

    private static void ValidateWindowsExecutable(string fileName)
    {
        using var stream = File.OpenRead(fileName);
        Span<byte> signature = stackalloc byte[2];
        if (stream.Read(signature) != 2 || signature[0] != (byte)'M' || signature[1] != (byte)'Z')
            throw new InvalidDataException("Application executable is not a valid Windows image.");
        stream.Position = 0x3c;
        Span<byte> offsetBytes = stackalloc byte[4];
        if (stream.Read(offsetBytes) != 4) throw new InvalidDataException("Windows image header is incomplete.");
        var peOffset = BinaryPrimitives.ReadUInt32LittleEndian(offsetBytes);
        if (peOffset > int.MaxValue || peOffset + 4 > stream.Length)
            throw new InvalidDataException("Windows image header is invalid.");
        stream.Position = peOffset;
        Span<byte> peSignature = stackalloc byte[4];
        if (stream.Read(peSignature) != 4 || peSignature[0] != (byte)'P' || peSignature[1] != (byte)'E'
            || peSignature[2] != 0 || peSignature[3] != 0)
            throw new InvalidDataException("Application executable is not a valid Windows image.");
    }
}
