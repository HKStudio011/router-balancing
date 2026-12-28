using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.SocketOwner.Generations;

/// <summary>Tạo launch metadata và protected bootstrap cho một Keeper generation.</summary>
public static class GenerationProcessSupervisor
{
    /// <summary>Tạo process start info với capability 256-bit chỉ được ghi qua stdin.</summary>
    public static GenerationLaunch CreateLaunch(Guid generationId, string generationDirectory,
        bool initializeStorage = false, string releaseId = "current")
    {
        ArgumentException.ThrowIfNullOrEmpty(generationDirectory);
        if (generationId == Guid.Empty)
            throw new ArgumentException("Generation ID cannot be empty.", nameof(generationId));

        var capability = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(generationDirectory, "Keeper", "RouterBalancing.Keeper.exe"),
            WorkingDirectory = generationDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("--bootstrap-stdin");

        return new GenerationLaunch(generationId, generationId.ToString("N"), capability,
            DateTime.UtcNow.Ticks, startInfo, initializeStorage, releaseId);
    }

    /// <summary>Start process và trao bootstrap qua stdin rồi đóng input; capability không vào command line.</summary>
    public static async Task<GenerationProcessHandle> StartAsync(GenerationLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        var process = Process.Start(launch.StartInfo)
            ?? throw new InvalidOperationException("Keeper process could not be started.");
        try
        {
            // Owner sống cùng Keeper và phải drain pipes; output đầy có thể chặn Keeper trước handshake.
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await WriteBootstrapAsync(process.StandardInput.BaseStream, launch);
            process.StandardInput.Close();
            return new GenerationProcessHandle(launch.GenerationId, process);
        }
        catch
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Process đã exit sau bootstrap failure.
            }
            process.Dispose();
            throw;
        }
    }

    /// <summary>Ghi bootstrap dưới dạng JSON vào stdin; không log capability.</summary>
    public static async Task WriteBootstrapAsync(Stream input, GenerationLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(launch);
        if (!input.CanWrite)
            throw new ArgumentException("Bootstrap stream must be writable.", nameof(input));

        var bootstrap = new GenerationBootstrap(launch.PipeName, launch.GenerationId,
            launch.Capability, launch.ProcessStartedUtcTicks, launch.MigrateDatabase, launch.ReleaseId);
        await JsonSerializer.SerializeAsync(input, bootstrap);
        await input.FlushAsync();
    }
}

/// <summary>Metadata cần thiết để start và handshake một generation.</summary>
public sealed record GenerationLaunch(Guid GenerationId, string PipeName, string Capability,
    long ProcessStartedUtcTicks, ProcessStartInfo StartInfo, bool MigrateDatabase = false,
    string ReleaseId = "current");
