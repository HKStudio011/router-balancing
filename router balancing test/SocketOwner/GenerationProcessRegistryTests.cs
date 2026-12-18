using System.Diagnostics;
using System.Reflection;
using RouterBalancing.SocketOwner.Generations;

namespace router_balancing_test.SocketOwner;

public sealed class GenerationProcessRegistryTests
{
    [Fact]
    public async Task RetireAsync_DisposesRetiredProcessHandle()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Process lifetime regression requires Windows.");
        var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "PING.EXE"),
            Arguments = "-t 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var registry = new GenerationProcessRegistry();
        var generationId = Guid.NewGuid();
        try
        {
            registry.Register(CreateHandle(generationId, process));
            await registry.RetireAsync(generationId);

            Assert.Throws<InvalidOperationException>(() => process.Handle);
        }
        finally
        {
            registry.Dispose();
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            process.Dispose();
        }
    }

    private static GenerationProcessHandle CreateHandle(Guid generationId, Process process) =>
        (GenerationProcessHandle)Activator.CreateInstance(typeof(GenerationProcessHandle),
            BindingFlags.Instance | BindingFlags.NonPublic, null, [generationId, process], null)!;
}
