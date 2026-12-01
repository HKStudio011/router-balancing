using System.Diagnostics;
using RouterBalancing.SocketOwner.Generations;
using router_balancing.Platforms.Windows;

namespace router_balancing_test.Update;

/// <summary>Kiểm tra stable launcher và registered process lifetime của generation.</summary>
public sealed class GenerationLifetimeTests
{
    [Fact]
    public void StartupRegistration_UsesRootLauncherInsteadOfVersionedPayload()
    {
        var versioned = Path.Combine("C:\\install", "Generations", "release-a", "App", "router-balancing.exe");
        var legacy = Path.Combine("C:\\legacy", "router-balancing.exe");

        Assert.Equal(Path.Combine("C:\\install", "router-balancing.exe"),
            StartupRegistration.ResolveStableLauncherPath(versioned));
        Assert.Equal(legacy, StartupRegistration.ResolveStableLauncherPath(legacy));
    }

    [Fact]
    public async Task Retire_StopsOnlyRegisteredProcessIdentity()
    {
        var directory = Directory.CreateTempSubdirectory("rb-lifetime-");
        Process? unrelated = null;
        try
        {
            var launch = GenerationProcessSupervisor.CreateLaunch(Guid.NewGuid(), directory.FullName);
            launch.StartInfo.FileName = "pwsh";
            launch.StartInfo.ArgumentList.Clear();
            launch.StartInfo.ArgumentList.Add("-NoProfile");
            launch.StartInfo.ArgumentList.Add("-Command");
            launch.StartInfo.ArgumentList.Add("while ($true) { Start-Sleep -Seconds 1 }");
            unrelated = StartSleepProcess();
            using var registry = new GenerationProcessRegistry();
            var running = await GenerationProcessSupervisor.StartAsync(launch);
            registry.Register(running);

            Assert.True(registry.Contains(running.GenerationId, running.ProcessId, running.StartedUtcTicks));
            await registry.RetireAsync(running.GenerationId);

            Assert.True(await running.WaitForExitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(unrelated.HasExited);
            Assert.False(registry.Contains(running.GenerationId, running.ProcessId, running.StartedUtcTicks));
        }
        finally
        {
            if (unrelated is { HasExited: false })
            {
                unrelated.Kill(entireProcessTree: true);
                unrelated.WaitForExit(5000);
            }
            unrelated?.Dispose();
            directory.Delete(recursive: true);
        }
    }

    private static Process StartSleepProcess()
    {
        var start = new ProcessStartInfo { FileName = "pwsh", UseShellExecute = false };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("while ($true) { Start-Sleep -Seconds 1 }");
        return Process.Start(start) ?? throw new InvalidOperationException("Cannot start test process.");
    }
}
