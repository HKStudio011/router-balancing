using System.Diagnostics;
using System.Text.Json;

namespace router_balancing_test.Update;

public sealed class ComponentUpdateFixtureTests
{
    [Fact]
    public void CreateProcess_UsesIsolatedComponentDirectories()
    {
        using var fixture = new ComponentUpdateFixture();

        var start = fixture.CreateProcess("pwsh");

        Assert.StartsWith(Path.GetTempPath(), fixture.Root, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(fixture.InstallRoot));
        Assert.True(Directory.Exists(fixture.StateDirectory));
        Assert.True(Directory.Exists(fixture.AppDataDirectory));
        Assert.True(Directory.Exists(fixture.LocalAppDataDirectory));
        Assert.Equal(fixture.InstallRoot, start.WorkingDirectory);
        Assert.Equal(Path.Combine(fixture.AppDataDirectory, "router-balancing"),
            start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"]);
        Assert.Equal(fixture.StateDirectory, start.Environment["ROUTER_BALANCING_RUNTIME_DIRECTORY"]);
        Assert.Equal(fixture.AppDataDirectory, start.Environment["APPDATA"]);
        Assert.Equal(fixture.LocalAppDataDirectory, start.Environment["LOCALAPPDATA"]);
    }

    [Fact]
    public void WriteSummaryAndCopyState_CreateAllowlistedEvidence()
    {
        using var fixture = new ComponentUpdateFixture();
        File.WriteAllText(Path.Combine(fixture.StateDirectory, "owner-startup-trace.log"), "HostStarting");
        File.WriteAllText(Path.Combine(fixture.StateDirectory, "owner-launch.json"), "{}");
        File.WriteAllText(Path.Combine(fixture.StateDirectory, "ignored.dll"), "not evidence");
        Directory.CreateDirectory(fixture.PersistentDataDirectory);
        File.WriteAllText(Path.Combine(fixture.PersistentDataDirectory, "startup-error.log"), "startup failed");

        var summaryPath = fixture.WriteSummary("fresh-start", new Dictionary<string, object?>
        {
            ["state"] = "Passed",
            ["requestCount"] = 1,
        });
        var evidenceDirectory = fixture.CopyStateEvidence("fresh-start");

        using var summary = JsonDocument.Parse(File.ReadAllText(summaryPath));
        Assert.Equal("Passed", summary.RootElement.GetProperty("state").GetString());
        Assert.Equal(1, summary.RootElement.GetProperty("requestCount").GetInt32());
        Assert.Equal(summaryPath, Path.Combine(evidenceDirectory, "summary.json"));
        Assert.True(File.Exists(Path.Combine(evidenceDirectory, "owner-startup-trace.log")));
        Assert.True(File.Exists(Path.Combine(evidenceDirectory, "owner-launch.json")));
        Assert.False(File.Exists(Path.Combine(evidenceDirectory, "ignored.dll")));
        Assert.True(File.Exists(Path.Combine(evidenceDirectory, "persistent-startup-error.log")));
    }

    [Fact]
    public void WriteSummary_ScenarioTraversal_IsRejected()
    {
        using var fixture = new ComponentUpdateFixture();

        Assert.Throws<InvalidDataException>(() => fixture.WriteSummary("../escape",
            new Dictionary<string, object?> { ["state"] = "Failed" }));
    }

    [Fact]
    public void Dispose_StopsFixtureProcessWithoutTouchingUnrelatedProcess()
    {
        var fixture = new ComponentUpdateFixture();
        var trackedStart = fixture.CreateProcess("pwsh");
        trackedStart.ArgumentList.Add("-NoProfile");
        trackedStart.ArgumentList.Add("-Command");
        trackedStart.ArgumentList.Add("Start-Sleep -Seconds 30");
        var tracked = Process.Start(trackedStart)!;
        var trackedId = tracked.Id;
        var unrelatedStart = new ProcessStartInfo("pwsh") { UseShellExecute = false };
        unrelatedStart.ArgumentList.Add("-NoProfile");
        unrelatedStart.ArgumentList.Add("-Command");
        unrelatedStart.ArgumentList.Add("Start-Sleep -Seconds 30");
        var unrelated = Process.Start(unrelatedStart)!;
        try
        {
            fixture.Track(tracked);

            fixture.Dispose();

            Assert.Throws<ArgumentException>(() => Process.GetProcessById(trackedId));
            Assert.False(unrelated.HasExited);
        }
        finally
        {
            if (!unrelated.HasExited) unrelated.Kill(entireProcessTree: true);
            unrelated.Dispose();
            tracked.Dispose();
            fixture.Dispose();
        }
    }
}
