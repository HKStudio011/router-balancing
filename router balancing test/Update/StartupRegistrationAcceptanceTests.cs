using System.IO.Compression;
using Microsoft.Win32;
using router_balancing.Platforms.Windows;

namespace router_balancing_test.Update;

/// <summary>Baseline Run target sau update; Windows-logon readiness thật được kiểm riêng sau implementation.</summary>
public sealed class StartupRegistrationAcceptanceTests
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "router-balancing";

    [Fact(Explicit = true)]
    public void StartWithWindows_UpdatedRunTargetExists()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Startup registration requires Windows.");
        var package = Path.GetFullPath(Environment.GetEnvironmentVariable("ROUTER_BALANCING_COMPONENT_PACKAGE")
            ?? throw new InvalidOperationException("A generation-only candidate package is required."));
        using var fixture = new ComponentUpdateFixture();
        string? previous = null;
        try
        {
            ZipFile.ExtractToDirectory(package, fixture.InstallRoot);
            var appExecutable = Path.Combine(fixture.InstallRoot, "App", "router-balancing.exe");
            var runTarget = StartupRegistration.ResolveStableLauncherPath(appExecutable);
            using (var key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
            {
                previous = key.GetValue(ValueName) as string;
                key.SetValue(ValueName, $"\"{runTarget}\"");
                var stored = key.GetValue(ValueName) as string;
                Assert.Equal($"\"{runTarget}\"", stored);
            }

            Assert.True(File.Exists(runTarget), $"Windows Run target does not exist: {runTarget}");
            fixture.WriteSummary("startup-registration", new Dictionary<string, object?>
            {
                ["state"] = "Passed",
                ["runTarget"] = runTarget,
                ["targetExists"] = true,
            });
        }
        catch (Exception ex)
        {
            fixture.WriteSummary("startup-registration", new Dictionary<string, object?>
            {
                ["state"] = "Failed",
                ["error"] = ex.ToString(),
            });
            throw;
        }
        finally
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (previous is null) key.DeleteValue(ValueName, throwOnMissingValue: false);
            else key.SetValue(ValueName, previous);
            fixture.CopyStateEvidence("startup-registration");
        }
    }
}
