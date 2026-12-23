using System.Diagnostics;
using Microsoft.Win32;

namespace router_balancing_test.Update;

/// <summary>T008/T020: entry HKCU Run do setup ghi trước logon fire đúng lúc RDP logon thật —
/// root bootstrapper chạy stable launch; test chỉ verify entry + process + fake request.
/// Dataset không assert: DatasetExport bị cache trong App đang chạy; đã chứng minh ở T017 (fresh r4).</summary>
public sealed class WindowsLogonAcceptanceTests
{
    [Fact(Explicit = true)]
    public async Task LogonStart_RunKeyEntry_OpensAppAndServesRequest()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows logon acceptance requires Windows.");
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        var stored = key?.GetValue("router-balancing") as string;
        Assert.False(string.IsNullOrWhiteSpace(stored), "Run key entry missing at logon.");
        var launcher = stored!.Trim().Trim('"');
        Assert.True(File.Exists(launcher), $"Run target does not exist: {launcher}");
        var installRoot = Path.GetDirectoryName(launcher)!;
        // T020 contract: stable layout → Run target = root launcher (bootstrapper), không phải App exe.
        Assert.Equal("router-balancing.exe", Path.GetFileName(launcher));

        var appExe = Path.Combine(installRoot, "App", "router-balancing.exe");
        Process? app = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(240);
        while (DateTime.UtcNow < deadline)
        {
            app = Process.GetProcesses().FirstOrDefault(candidate =>
            {
                try
                {
                    return string.Equals(candidate.MainModule?.FileName, appExe,
                        StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
                    or System.ComponentModel.Win32Exception)
                {
                    return false;
                }
            });
            if (app is not null) break;
            await Task.Delay(1000);
        }
        Assert.NotNull(app);
        Assert.False(app!.HasExited);

        // App logon dùng profile thật của rbGates: GetFolderPath(UserProfile) bỏ qua env override,
        // nên trỏ đúng DB mà App đang dùng dù test host bị Run-GateInline đổi APPDATA/USERPROFILE.
        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "AppData", "Roaming", "router-balancing");
        var port = ComponentRequestProbe.ReadConfiguredPort(dataDirectory);
        await LegacyReleasedUpdateAcceptanceTests.WaitForHealthAsync(port);
        Assert.False(app.HasExited);

        var evidence = Environment.GetEnvironmentVariable("ROUTER_BALANCING_ACCEPTANCE_EVIDENCE")
            ?? throw new InvalidOperationException("Evidence root is required.");
        var datasetDirectory = Path.Combine(evidence, "windows-logon-dataset");
        Directory.CreateDirectory(datasetDirectory);
        await using var provider = new FakeLlmProvider();
        await provider.StartAsync();
        var clientKey = await ComponentRequestProbe.SeedAsync(dataDirectory, datasetDirectory, provider,
            TestContext.Current.CancellationToken);
        var request = await ComponentRequestProbe.SendAsync(dataDirectory, port, datasetDirectory, provider,
            TestContext.Current.CancellationToken, clientKey: clientKey, requireDatasetRecord: false);
        Assert.False(app.HasExited);

        var summaryDirectory = Path.Combine(evidence, "windows-logon");
        Directory.CreateDirectory(summaryDirectory);
        File.WriteAllText(Path.Combine(summaryDirectory, "summary.json"),
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["state"] = "Passed",
                ["runTarget"] = launcher,
                ["installRoot"] = installRoot,
                ["appProcessId"] = app.Id,
                ["publicPort"] = port,
                ["dataDirectory"] = dataDirectory,
                ["requestId"] = request.RequestId,
                ["responseMarker"] = request.ResponseMarker,
            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }
}
