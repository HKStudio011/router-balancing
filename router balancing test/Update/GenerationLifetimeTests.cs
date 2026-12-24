using System.Diagnostics;
using System.Reflection;
using RouterBalancing.SocketOwner.Generations;
using router_balancing.Platforms.Windows;

namespace router_balancing_test.Update;

/// <summary>Kiểm tra stable launcher và registered process lifetime của generation.</summary>
[Collection("SingleInstance")]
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
    public void StartupRegistration_StableLayoutUsesRootLauncher()
    {
        var install = Directory.CreateTempSubdirectory("rb-stable-launcher-");
        try
        {
            Directory.CreateDirectory(Path.Combine(install.FullName, "App"));
            Directory.CreateDirectory(Path.Combine(install.FullName, "Owner"));
            File.WriteAllText(Path.Combine(install.FullName, "bundle.json"), "{}");
            var appExe = Path.Combine(install.FullName, "App", "router-balancing.exe");
            File.WriteAllText(appExe, "app");

            // Stable layout (post-migration): Run key phải trỏ root launcher (bootstrapper),
            // không phải App exe — logon đi qua orchestration đầy đủ của stable launch.
            Assert.Equal(Path.Combine(install.FullName, "router-balancing.exe"),
                StartupRegistration.ResolveStableLauncherPath(appExe));

            // launcher.cmd còn tồn tại (nested era) thì ưu tiên trỏ nó.
            File.WriteAllText(Path.Combine(install.FullName, "router-balancing-launcher.cmd"), "launcher");
            Assert.Equal(Path.Combine(install.FullName, "router-balancing-launcher.cmd"),
                StartupRegistration.ResolveStableLauncherPath(appExe));
        }
        finally
        {
            install.Delete(recursive: true);
        }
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

            Assert.True(await WaitForExitByPidAsync(running.ProcessId));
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
            DeleteDirectoryWithRetry(directory.FullName);
        }
    }

    [Fact]
    public async Task RetireAsync_NaturalExit_WaitsBeforeReturning()
    {
        var directory = Directory.CreateTempSubdirectory("rb-lifetime-drain-");
        var marker = Path.Combine(directory.FullName, "drained.txt");
        var previousError = Console.Error;
        var errors = new StringWriter();
        try
        {
            var launch = GenerationProcessSupervisor.CreateLaunch(Guid.NewGuid(), directory.FullName);
            var command = $"Start-Sleep -Milliseconds 400; [System.IO.File]::WriteAllText('{marker.Replace("'", "''")}', 'done')";
            var encodedCommand = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(command));
            launch.StartInfo.FileName = "pwsh";
            launch.StartInfo.ArgumentList.Clear();
            launch.StartInfo.ArgumentList.Add("-NoProfile");
            launch.StartInfo.ArgumentList.Add("-EncodedCommand");
            launch.StartInfo.ArgumentList.Add(encodedCommand);
            using var registry = new GenerationProcessRegistry();
            var running = await GenerationProcessSupervisor.StartAsync(launch);
            registry.Register(running);
            Console.SetError(errors);

            await registry.RetireAsync(running.GenerationId, TimeSpan.FromSeconds(30));

            Assert.True(File.Exists(marker));
            Assert.Equal(string.Empty, errors.ToString());
        }
        finally
        {
            Console.SetError(previousError);
            errors.Dispose();
            if (Directory.Exists(directory.FullName)) DeleteDirectoryWithRetry(directory.FullName);
        }
    }

    [Fact]
    public async Task RetireAsync_ConcurrentCallers_WaitForSameProcessStop()
    {
        var directory = Directory.CreateTempSubdirectory("rb-lifetime-concurrent-");
        GenerationProcessHandle? running = null;
        try
        {
            var launch = GenerationProcessSupervisor.CreateLaunch(Guid.NewGuid(), directory.FullName);
            launch.StartInfo.FileName = "pwsh";
            launch.StartInfo.ArgumentList.Clear();
            launch.StartInfo.ArgumentList.Add("-NoProfile");
            launch.StartInfo.ArgumentList.Add("-Command");
            launch.StartInfo.ArgumentList.Add("while ($true) { Start-Sleep -Seconds 1 }");
            using var registry = new GenerationProcessRegistry();
            running = await GenerationProcessSupervisor.StartAsync(launch);
            registry.Register(running);

            var first = registry.RetireAsync(running.GenerationId, TimeSpan.FromMilliseconds(300));
            var second = registry.RetireAsync(running.GenerationId, TimeSpan.FromMilliseconds(300));
            await Task.Delay(50);

            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await WaitForExitByPidAsync(running.ProcessId));
        }
        finally
        {
            if (running is not null)
            {
                try
                {
                    using var process = Process.GetProcessById(running.ProcessId);
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch (ArgumentException) { }
            }
            if (Directory.Exists(directory.FullName)) DeleteDirectoryWithRetry(directory.FullName);
        }
    }

    [Fact]
    public async Task RetireAllAsync_ConcurrentRetirement_WaitsForSameProcessStop()
    {
        var directory = Directory.CreateTempSubdirectory("rb-lifetime-retire-all-");
        GenerationProcessHandle? running = null;
        try
        {
            var launch = GenerationProcessSupervisor.CreateLaunch(Guid.NewGuid(), directory.FullName);
            launch.StartInfo.FileName = "pwsh";
            launch.StartInfo.ArgumentList.Clear();
            launch.StartInfo.ArgumentList.Add("-NoProfile");
            launch.StartInfo.ArgumentList.Add("-Command");
            launch.StartInfo.ArgumentList.Add("while ($true) { Start-Sleep -Seconds 1 }");
            using var registry = new GenerationProcessRegistry();
            running = await GenerationProcessSupervisor.StartAsync(launch);
            registry.Register(running);

            var retirement = registry.RetireAsync(running.GenerationId, TimeSpan.FromMilliseconds(300));
            var retireAll = registry.RetireAllAsync();
            await Task.Delay(50);

            Assert.False(retirement.IsCompleted);
            Assert.False(retireAll.IsCompleted);
            await Task.WhenAll(retirement, retireAll).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await WaitForExitByPidAsync(running.ProcessId));
        }
        finally
        {
            if (running is not null)
            {
                try
                {
                    using var process = Process.GetProcessById(running.ProcessId);
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch (ArgumentException) { }
            }
            if (Directory.Exists(directory.FullName)) DeleteDirectoryWithRetry(directory.FullName);
        }
    }

    [Fact]
    public async Task RetireAsync_Failure_RemainsVisibleToLaterCallers()
    {
        using var registry = new GenerationProcessRegistry();
        var generationId = Guid.NewGuid();
        var current = Process.GetCurrentProcess();
        var handle = (GenerationProcessHandle)Activator.CreateInstance(typeof(GenerationProcessHandle),
            BindingFlags.Instance | BindingFlags.NonPublic, null, [generationId, current], null)!;
        current.Dispose();
        registry.Register(handle);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.RetireAsync(generationId, TimeSpan.FromMilliseconds(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.RetireAsync(generationId, TimeSpan.FromMilliseconds(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.RetireAllAsync());
    }

    [Fact]
    public async Task RetireAsync_Timeout_LogsBeforeForcedStop()
    {
        var directory = Directory.CreateTempSubdirectory("rb-lifetime-timeout-");
        var previousError = Console.Error;
        var errors = new StringWriter();
        try
        {
            var launch = GenerationProcessSupervisor.CreateLaunch(Guid.NewGuid(), directory.FullName);
            launch.StartInfo.FileName = "pwsh";
            launch.StartInfo.ArgumentList.Clear();
            launch.StartInfo.ArgumentList.Add("-NoProfile");
            launch.StartInfo.ArgumentList.Add("-Command");
            launch.StartInfo.ArgumentList.Add("while ($true) { Start-Sleep -Seconds 1 }");
            using var registry = new GenerationProcessRegistry();
            var running = await GenerationProcessSupervisor.StartAsync(launch);
            registry.Register(running);
            Console.SetError(errors);

            await registry.RetireAsync(running.GenerationId, TimeSpan.FromMilliseconds(100));

            Assert.Contains("did not exit within", errors.ToString());
            Assert.True(await WaitForExitByPidAsync(running.ProcessId));
        }
        finally
        {
            Console.SetError(previousError);
            errors.Dispose();
            if (Directory.Exists(directory.FullName)) DeleteDirectoryWithRetry(directory.FullName);
        }
    }

    private static void DeleteDirectoryWithRetry(string path)
    {
        // Windows có thể nhả handle của forced-stopped process sau WaitForExit một nhịp ngắn.
        // Retry có trần: lock còn sau 2s vẫn là leak thật và phải fail, không được nuốt.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 20)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static async Task<bool> WaitForExitByPidAsync(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            return true;
        }
        catch (ArgumentException)
        {
            return true;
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
