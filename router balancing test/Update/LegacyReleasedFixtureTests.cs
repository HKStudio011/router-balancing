using System.Diagnostics;

namespace router_balancing_test.Update;

public sealed class LegacyReleasedFixtureTests
{
    [Fact]
    public void CreateProcess_UsesOnlyIsolatedDirectories()
    {
        using var fixture = new LegacyReleasedFixture();

        var start = fixture.CreateProcess("pwsh");

        Assert.Equal(fixture.InstallRoot, start.WorkingDirectory);
        Assert.StartsWith(fixture.Root, start.Environment["APPDATA"], StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(fixture.Root, start.Environment["LOCALAPPDATA"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(fixture.StateDirectory, start.Environment["ROUTER_BALANCING_DATA_DIRECTORY"]);
    }

    [Fact]
    public void CreateProcess_OutputCapture_IsExplicit()
    {
        using var fixture = new LegacyReleasedFixture();

        var start = fixture.CreateProcess("pwsh");
        var capture = fixture.CreateProcess("pwsh", captureOutput: true);

        Assert.False(start.RedirectStandardOutput);
        Assert.False(start.RedirectStandardError);
        Assert.True(capture.RedirectStandardOutput);
        Assert.True(capture.RedirectStandardError);
    }

    [Fact]
    public void Constructor_ProductionRoot_IsRejected()
    {
        Assert.Throws<InvalidOperationException>(() => new LegacyReleasedFixture(
            @"D:\Program Files\Router Balancing"));
    }

    [Fact]
    public void RequireReleasedFile_Traversal_IsRejected()
    {
        var root = Directory.CreateTempSubdirectory("rb-fixture-assets-");
        try
        {
            Assert.Throws<InvalidDataException>(() => LegacyReleasedFixture.RequireReleasedFile(
                root.FullName, "../outside.zip"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Dispose_TransientFileLock_RetriesUntilRelease()
    {
        var fixture = new LegacyReleasedFixture();
        var path = Path.Combine(fixture.Root, "clrjit.dll");
        File.WriteAllText(path, "runtime");
        using var lockStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var dispose = Task.Run(() => fixture.Dispose());
        await Task.Delay(200);
        Assert.False(dispose.IsCompleted);
        await lockStream.DisposeAsync();

        // Fixture retry budget là 20×250ms; dưới load song song dispose có thể cần hết vòng retries,
        // nên chờ rộng ngoài budget đó thay vì đúng bằng nó.
        await dispose.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(Directory.Exists(fixture.Root));
    }

    [Fact]
    public void Dispose_DisposedTrackedProcess_DoesNotPreventCleanup()
    {
        var fixture = new LegacyReleasedFixture();
        var disposed = new Process();
        disposed.Dispose();
        fixture.Track(disposed);

        fixture.Dispose();

        Assert.False(Directory.Exists(fixture.Root));
    }

    [Fact]
    public void Dispose_UntrackedProcessUnderRoot_IsStoppedWithoutTouchingUnrelated()
    {
        var fixture = new LegacyReleasedFixture();
        var shell = Path.Combine(fixture.InstallRoot, "pwsh.exe");
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe"), shell);
        var rootProcess = Process.Start(new ProcessStartInfo
        {
            FileName = shell,
            WorkingDirectory = fixture.InstallRoot,
            UseShellExecute = false,
            Arguments = "-NoProfile -Command Start-Sleep -Seconds 30",
        })!;
        var rootProcessId = rootProcess.Id;
        var unrelated = Process.Start(new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false,
            Arguments = "-NoProfile -Command Start-Sleep -Seconds 30",
        })!;
        try
        {
            fixture.Dispose();

            Assert.Throws<ArgumentException>(() => Process.GetProcessById(rootProcessId));
            Assert.False(unrelated.HasExited);
            Assert.False(Directory.Exists(fixture.Root));
        }
        finally
        {
            if (!rootProcess.HasExited) rootProcess.Kill(entireProcessTree: true);
            if (!unrelated.HasExited) unrelated.Kill(entireProcessTree: true);
            rootProcess.Dispose();
            unrelated.Dispose();
            fixture.Dispose();
        }
    }

    [Fact]
    public void Dispose_StopsOnlyTrackedProcesses()
    {
        var fixture = new LegacyReleasedFixture();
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
