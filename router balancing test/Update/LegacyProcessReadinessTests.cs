using System.Diagnostics;
using System.Runtime.Versioning;
using RouterBalancing.LegacyMigrationBootstrap;

namespace router_balancing_test.Update;

[SupportedOSPlatform("windows")]
public sealed class LegacyProcessReadinessTests
{
    [Fact]
    public async Task WaitAsync_ProcessWithOwnedHealthEndpoint_Returns()
    {
        var root = Directory.CreateTempSubdirectory("rb-readiness-").FullName;
        var repositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
        var project = Path.Combine(repositoryRoot, "router balancing test", "Fixtures", "LegacyHealthApp",
            "LegacyHealthApp.csproj");
        var build = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = repositoryRoot,
            UseShellExecute = false,
        };
        build.ArgumentList.Add("build");
        build.ArgumentList.Add(project);
        build.ArgumentList.Add("--output");
        build.ArgumentList.Add(root);
        build.ArgumentList.Add("-p:BaseIntermediateOutputPath=" + Path.Combine(root, "obj") + Path.DirectorySeparatorChar);
        using (var buildProcess = Process.Start(build) ?? throw new InvalidOperationException("Cannot build health fixture."))
        {
            await buildProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
            Assert.True(buildProcess.ExitCode == 0, $"Health fixture build exited with {buildProcess.ExitCode}.");
        }

        var state = Directory.CreateDirectory(Path.Combine(root, "state")).FullName;
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(root, "router-balancing.exe"),
            WorkingDirectory = root,
            UseShellExecute = false,
        };
        start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"] = state;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start health fixture.");
        try
        {
            await LegacyProcessReadiness.WaitAsync(process, TimeSpan.FromSeconds(15), CancellationToken.None);
            var port = int.Parse(await File.ReadAllTextAsync(Path.Combine(state, "legacy-health.port")));
            Assert.Contains(port, LegacyProcessReadiness.GetListeningPorts(process.Id));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            for (var attempt = 0; attempt < 20 && Directory.Exists(root); attempt++)
            {
                try
                {
                    Directory.Delete(root, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt == 19) throw;
                    await Task.Delay(250);
                }
            }
        }
    }
}
