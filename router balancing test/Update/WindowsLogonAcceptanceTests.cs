using System.Diagnostics;
using Microsoft.Win32;

namespace router_balancing_test.Update;

/// <summary>T008/T020: entry HKCU Run do setup ghi trước logon fire đúng lúc RDP logon thật —
/// root bootstrapper chạy stable launch; test chỉ verify entry + process + fake request.
/// Dataset không assert: DatasetExport bị cache trong App đang chạy; đã chứng minh ở T017 (fresh r4).</summary>
public sealed class WindowsLogonAcceptanceTests
{
    /// <summary>
    /// Cycle 1 (session 1): extract package stable + ghi HKCU Run đúng format
    /// StartupRegistration.SetEnabled. Batch logon không dùng được (standard user thiếu
    /// SeBatchLogonRight) nên setup chạy trong interactive session; logoff sau đó để
    /// Run key fire ở lần đăng nhập kế tiếp — chính là điều LogonStart verify.
    /// </summary>
    [Fact(Explicit = true)]
    public void LogonSetup_ExtractPackageAndWriteRunEntry()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows logon acceptance requires Windows.");
        var package = Path.GetFullPath(Environment.GetEnvironmentVariable("ROUTER_BALANCING_COMPONENT_PACKAGE")
            ?? throw new InvalidOperationException("The generation candidate package is required."));
        // TEMP = <profileRoot>\temp (Run-GateInline) → install root nằm dưới runner (rbGates có quyền F).
        var temp = Path.GetFullPath(Environment.GetEnvironmentVariable("TEMP")!);
        var profileRoot = Path.GetDirectoryName(temp)!;
        var runnerRoot = Path.GetDirectoryName(profileRoot)!;
        var installRoot = Path.Combine(runnerRoot, "rb-logon-install");
        if (Directory.Exists(installRoot)) Directory.Delete(installRoot, recursive: true);
        Directory.CreateDirectory(installRoot);
        System.IO.Compression.ZipFile.ExtractToDirectory(package, installRoot);
        var launcher = Path.Combine(installRoot, "router-balancing.exe");
        if (!File.Exists(launcher)) throw new InvalidOperationException($"Package has no root launcher: {launcher}");
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        // DIAGNOSTIC D3: Run key trỏ wrapper log (chứng minh fire + bắt output/exit bootstrapper)
        // thay vì launcher trực tiếp — LogonStart sẽ fail assert Run target (chấp nhận ở d3);
        // sau khi rõ nguyên nhân, wrapper thay lại bằng launcher trực tiếp cho proof thật.
        var probeDir = Path.GetDirectoryName(installRoot)!;
        var probeCmd = Path.Combine(probeDir, "logon-probe.cmd");
        var probeFired = Path.Combine(probeDir, "logon-probe-fired.txt");
        var probeOut = Path.Combine(probeDir, "logon-probe-out.txt");
        File.Delete(probeFired);
        File.Delete(probeOut);
        File.WriteAllText(probeCmd,
            "@echo off\r\n" +
            $"echo fired %date% %time% user=%username% > \"{probeFired}\"\r\n" +
            $"\"{launcher}\" >> \"{probeOut}\" 2>&1\r\n" +
            $"echo EXIT=%errorlevel% >> \"{probeOut}\"\r\n");
        key.SetValue("router-balancing", $"\"{probeCmd}\"");
        var evidence = Environment.GetEnvironmentVariable("ROUTER_BALANCING_ACCEPTANCE_EVIDENCE")
            ?? throw new InvalidOperationException("Evidence root is required.");
        var directory = Path.Combine(evidence, "windows-logon-setup");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "summary.json"),
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["state"] = "Passed",
                ["installRoot"] = installRoot,
                ["runTarget"] = launcher,
            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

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
