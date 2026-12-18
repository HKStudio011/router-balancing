using System.Diagnostics;
using System.IO.Compression;
using RouterBalancing.Core.Update;
using static router_balancing_test.Update.LegacyReleasedUpdateAcceptanceTests;

namespace router_balancing_test.Update;

/// <summary>Baseline fresh-extract: một entry point, UI thật và request/dataset.</summary>
public sealed class ComponentFreshInstallAcceptanceTests
{
    [Fact(Explicit = true)]
    public async Task FreshExtract_RootEntry_StartsAllAndServesRequest()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Fresh install acceptance requires Windows/WebView2.");
        var package = Path.GetFullPath(Environment.GetEnvironmentVariable("ROUTER_BALANCING_COMPONENT_PACKAGE")
            ?? throw new InvalidOperationException("A generation-only candidate package is required."));
        using var fixture = new ComponentUpdateFixture();
        var datasetDirectory = Path.Combine(fixture.Root, "dataset");
        Process? app = null;
        Process? appProcess = null;
        var publicPort = 0;
        var debugPort = 0;
        var stage = "NotStarted";
        try
        {
            ZipFile.ExtractToDirectory(package, fixture.InstallRoot);
            var rootExecutable = Path.Combine(fixture.InstallRoot, "router-balancing.exe");
            Assert.True(File.Exists(rootExecutable), $"Fresh package has no root entry point: {rootExecutable}");

            // Acceptance publish dùng Debug: AppSettingsService.Port mặc định 8417 (Release là 8317).
            publicPort = 8417;
            debugPort = FreePort();
            var start = fixture.CreateProcess(rootExecutable);
            start.Environment["ROUTER_BALANCING_LEGACY_MIGRATION_PORT"] = publicPort.ToString();
            start.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = PackageSignatureVerifier.ReleasePublicKeyBase64;
            WebViewReadinessProbe.ConfigureForProcessStart(start, debugPort);
            app = Process.Start(start) ?? throw new InvalidOperationException("Cannot start fresh root entry point.");
            fixture.Track(app);
            var launched = await WaitOutcomeAsync(fixture.StateDirectory);
            Assert.Equal("Committed", launched.State);
            Assert.True(launched.AppProcessId > 0);
            TrackRootProcesses(fixture.Released);
            appProcess = Process.GetProcessById(launched.AppProcessId!.Value);
            stage = "WaitingForOwnerHealth";
            await WaitForHealthAsync(publicPort);
            stage = "WaitingForUiReadiness";
            var ui = await WebViewReadinessProbe.WaitForDashboardAsync(debugPort,
                TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            Assert.False(appProcess.HasExited);

            stage = "SendingFakeRequest";
            await using var provider = new FakeLlmProvider();
            await provider.StartAsync();
            var request = await ComponentRequestProbe.SendAsync(fixture.PersistentDataDirectory, publicPort,
                datasetDirectory, provider, TestContext.Current.CancellationToken);
            Assert.Equal(provider.ResponseMarker, request.ResponseMarker);
            Assert.False(appProcess.HasExited);
            fixture.WriteSummary("fresh-install", new Dictionary<string, object?>
            {
                ["state"] = "Passed",
                ["rootEntryPoint"] = rootExecutable,
                ["appProcessId"] = appProcess.Id,
                ["appRunning"] = !appProcess.HasExited,
                ["uiPageWebSocketUrl"] = ui.PageWebSocketUrl,
                ["requestId"] = request.RequestId,
                ["responseMarker"] = request.ResponseMarker,
            });
        }
        catch (Exception ex)
        {
            fixture.WriteSummary("fresh-install", new Dictionary<string, object?>
            {
                ["state"] = "Failed",
                ["stage"] = stage,
                ["error"] = ex.ToString(),
                ["appProcessId"] = appProcess?.Id,
                ["appRunning"] = appProcess is { HasExited: false },
                ["appExitCode"] = appProcess is { HasExited: true } ? appProcess.ExitCode : null,
                ["debugPort"] = debugPort,
                ["publicPort"] = publicPort,
                ["cdpSnapshot"] = await CaptureCdpSnapshotAsync(debugPort, fixture.StateDirectory),
            });
            throw;
        }
        finally
        {
            fixture.CopyStateEvidence("fresh-install");
        }
    }

    private static async Task<string> CaptureCdpSnapshotAsync(int debugPort, string stateDirectory)
    {
        if (debugPort <= 0) return "CDP was not configured.";
        var response = await RunSnapshotProcessAsync("curl.exe", ["-sS", "--max-time", "10",
            $"http://127.0.0.1:{debugPort}/json/list"]);
        var localhost = await RunSnapshotProcessAsync("curl.exe", ["-sS", "--max-time", "10",
            $"http://localhost:{debugPort}/json/list"]);
        var listenerCommand = "$c=Get-NetTCPConnection -LocalPort " + debugPort +
            " -ErrorAction SilentlyContinue; $c | ForEach-Object { $p=Get-Process -Id $_.OwningProcess " +
            "-ErrorAction SilentlyContinue; [PSCustomObject]@{Address=$_.LocalAddress;Port=$_.LocalPort;" +
            "State=$_.State;Pid=$_.OwningProcess;Process=$p.ProcessName;Path=$p.Path} } | ConvertTo-Json -Compress";
        var listener = await RunSnapshotProcessAsync("pwsh", ["-NoProfile", "-Command", listenerCommand]);
        const string processCommand = "Get-CimInstance Win32_Process | Where-Object { $_.Name -match 'msedge|webview' -and $_.CommandLine -match 'router-balancing|webview2|remote-debugging' } | Select-Object ProcessId,ParentProcessId,Name,CommandLine | ConvertTo-Json -Compress";
        var processes = await RunSnapshotProcessAsync("pwsh", ["-NoProfile", "-Command", processCommand]);
        var activePortPath = Path.Combine(stateDirectory, "webview2", "EBWebView", "DevToolsActivePort");
        var activePort = File.Exists(activePortPath) ? await File.ReadAllTextAsync(activePortPath) : "DevToolsActivePort is missing";
        const string policyCommand = "$paths=@('HKLM:\\SOFTWARE\\Policies\\Microsoft\\Edge','HKCU:\\SOFTWARE\\Policies\\Microsoft\\Edge'); $results=foreach($path in $paths){ Get-ItemProperty -Path $path -Name RemoteDebuggingAllowed,DeveloperToolsAvailability -ErrorAction SilentlyContinue | Select-Object PSPath,RemoteDebuggingAllowed,DeveloperToolsAvailability }; $results | ConvertTo-Json -Compress";
        var policies = await RunSnapshotProcessAsync("pwsh", ["-NoProfile", "-Command", policyCommand]);
        return $"CURL\n{response}\nLOCALHOST\n{localhost}\nLISTENER\n{listener}\nACTIVE_PORT\n{activePort}\nPOLICIES\n{policies}\nPROCESSES\n{processes}";
    }

    private static async Task<string> RunSnapshotProcessAsync(string fileName, IReadOnlyList<string> arguments)
    {
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Snapshot process failed to start.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var text = $"exit={process.ExitCode}\n{await output}\n{await error}";
            return text.Length <= 8000 ? text : text[..8000];
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}
