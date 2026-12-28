using System.Diagnostics;
using System.IO.Compression;
using RouterBalancing.Contracts.Readiness;
using RouterBalancing.Core.Update;
using static router_balancing_test.Update.LegacyReleasedUpdateAcceptanceTests;

namespace router_balancing_test.Update;

/// <summary>Baseline fresh-extract: một entry point; UI readiness theo contract product
/// (readiness-pipe ACK sau Dashboard render mà stable-launch bắt buộc trước AppStarted);
/// request/dataset. CDP DOM-check không dùng: product strip --remote-debugging-* có chủ đích
/// (AppReadinessPipe.ConfigureForProcessStart, security hardening 6e43dfc).
/// Dataset-export settings chỉ có hiệu lực sau khi process start (AppSettingsService cache lúc
/// ctor) nên test seed sau first launch rồi restart stack trước khi probe — đúng pattern
/// DatasetUpdateAcceptanceTests ("restart sau seed mới phản ánh Dataset Export").</summary>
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
        var stage = "NotStarted";
        try
        {
            ZipFile.ExtractToDirectory(package, fixture.InstallRoot);
            var rootExecutable = Path.Combine(fixture.InstallRoot, "router-balancing.exe");
            Assert.True(File.Exists(rootExecutable), $"Fresh package has no root entry point: {rootExecutable}");

            // Acceptance payload là Release (quickstart 004): Owner mặc định bind 8317 thay vì
            // 8417 của Debug publish — đọc listener thật của Owner dưới install root sau commit.
            app = Process.Start(CreateRootStart(fixture, rootExecutable, 8417))
                ?? throw new InvalidOperationException("Cannot start fresh root entry point.");
            fixture.Track(app);
            // Stable-launch bắt buộc readiness-pipe ACK sau Dashboard render — bằng chứng UI theo contract product.
            var launched = await WaitOutcomeAsync(fixture.StateDirectory);
            Assert.Equal("Committed", launched.State);
            Assert.True(launched.AppProcessId > 0);
            TrackRootProcesses(fixture.Released);
            appProcess = Process.GetProcessById(launched.AppProcessId!.Value);
            stage = "DiscoveringOwnerPort";
            publicPort = await DiscoverOwnerPortAsync(fixture);
            stage = "WaitingForOwnerHealth";
            await WaitForHealthAsync(publicPort);
            Assert.False(appProcess.HasExited);
            var firstAppProcessId = launched.AppProcessId!.Value;

            // First launch chạy xong storage init thật (DatabaseMigrated/seed) trước khi seed settings.
            stage = "SeedingSettings";
            await using var provider = new FakeLlmProvider();
            await provider.StartAsync();
            var clientKey = await ComponentRequestProbe.SeedAsync(fixture.PersistentDataDirectory, datasetDirectory,
                provider, TestContext.Current.CancellationToken);

            stage = "StoppingStackForReseededLaunch";
            await StopProcessesUnderAsync(fixture.Root);
            Assert.Equal(0, CountProcessesUnder(fixture.Root));

            // Second launch = flow production thật (đóng app, mở lại): owner/app start sau seed
            // nên cache settings chứa DatasetExport; outcome mới phải mang AppProcessId khác first.
            stage = "WaitingForSecondLaunch";
            using var secondBootstrapper = Process.Start(CreateRootStart(fixture, rootExecutable, publicPort))
                ?? throw new InvalidOperationException("Cannot restart fresh root entry point.");
            // Ngân chờ phải rộng hơn timeout ACK 60s của chính bootstrapper — probe không được
            // ngặt hơn product (cùng nguyên tắc WaitForHealthAsync); máy chậm cần thời gian cold start.
            await secondBootstrapper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
            Assert.Equal(0, secondBootstrapper.ExitCode);
            var relaunched = await WaitOutcomeAsync(fixture.StateDirectory);
            Assert.Equal("Committed", relaunched.State);
            Assert.True(relaunched.AppProcessId > 0);
            Assert.NotEqual(firstAppProcessId, relaunched.AppProcessId);
            TrackRootProcesses(fixture.Released);
            appProcess = Process.GetProcessById(relaunched.AppProcessId!.Value);
            await WaitForHealthAsync(publicPort);
            Assert.False(appProcess.HasExited);

            stage = "SendingFakeRequest";
            var request = await ComponentRequestProbe.SendAsync(fixture.PersistentDataDirectory, publicPort,
                datasetDirectory, provider, TestContext.Current.CancellationToken, clientKey: clientKey);
            Assert.Equal(provider.ResponseMarker, request.ResponseMarker);
            Assert.False(appProcess.HasExited);

            // T017 corrupted-runtime: runtime role/epoch state hỏng phải tự hồi phục
            // (owner mới issue epoch/records) mà không mất DB/settings/dataset.
            stage = "CorruptingRuntime";
            await StopProcessesUnderAsync(fixture.Root);
            Assert.Equal(0, CountProcessesUnder(fixture.Root));
            foreach (var relative in new[]
                     {
                         "owner-launch.json", "current-generation.json",
                         "runtime/owner-epoch", "runtime/ui-owner.json", "runtime/updater-owner.json",
                     })
            {
                var path = Path.Combine(fixture.StateDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(path)) File.WriteAllText(path, "corrupted-by-acceptance");
            }

            stage = "WaitingForRecoveredLaunch";
            using var thirdBootstrapper = Process.Start(CreateRootStart(fixture, rootExecutable, publicPort))
                ?? throw new InvalidOperationException("Cannot restart fresh root entry point after corruption.");
            await thirdBootstrapper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
            Assert.Equal(0, thirdBootstrapper.ExitCode);
            var recovered = await WaitOutcomeAsync(fixture.StateDirectory);
            Assert.Equal("Committed", recovered.State);
            Assert.True(recovered.AppProcessId > 0);
            Assert.NotEqual(relaunched.AppProcessId, recovered.AppProcessId);
            TrackRootProcesses(fixture.Released);
            appProcess = Process.GetProcessById(recovered.AppProcessId!.Value);
            await WaitForHealthAsync(publicPort);
            Assert.False(appProcess.HasExited);

            stage = "SendingFakeRequestAfterRecovery";
            var afterRecovery = await ComponentRequestProbe.SendAsync(fixture.PersistentDataDirectory, publicPort,
                datasetDirectory, provider, TestContext.Current.CancellationToken, clientKey: clientKey);
            Assert.Equal(provider.ResponseMarker, afterRecovery.ResponseMarker);
            Assert.NotEqual(request.RequestId, afterRecovery.RequestId);
            Assert.False(appProcess.HasExited);
            var datasetRecords = DatasetEvidenceReader.CountRecords(datasetDirectory);
            Assert.Equal(2, datasetRecords);
            fixture.WriteSummary("fresh-install", new Dictionary<string, object?>
            {
                ["state"] = "Passed",
                ["rootEntryPoint"] = rootExecutable,
                ["appProcessId"] = appProcess.Id,
                ["firstLaunchAppProcessId"] = firstAppProcessId,
                ["recoveredAppProcessId"] = recovered.AppProcessId,
                ["appRunning"] = !appProcess.HasExited,
                ["requestId"] = request.RequestId,
                ["responseMarker"] = request.ResponseMarker,
                ["recoveredRequestId"] = afterRecovery.RequestId,
                ["datasetRecordCount"] = datasetRecords,
            });
        }
        catch (Exception ex)
        {
            // appProcess lấy qua GetProcessById không có handle từ Start — ExitCode/HasExited
            // có thể ném InvalidOperationException; summary bắt buộc ghi được để không che lỗi gốc.
            fixture.WriteSummary("fresh-install", new Dictionary<string, object?>
            {
                ["state"] = "Failed",
                ["stage"] = stage,
                ["error"] = ex.ToString(),
                ["appProcessId"] = appProcess?.Id,
                ["appRunning"] = TryIsRunning(appProcess),
                ["appExitCode"] = TryGetExitCode(appProcess),
                ["publicPort"] = publicPort,
            });
            throw;
        }
        finally
        {
            fixture.CopyStateEvidence("fresh-install");
        }
    }

    /// <summary>Process lấy qua GetProcessById có thể ném khi truy vấn trạng thái sau khi chết —
    /// summary failure bắt buộc đọc được mà không che lỗi gốc.</summary>
    private static bool TryIsRunning(Process? process)
    {
        if (process is null) return false;
        try { return !process.HasExited; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static int? TryGetExitCode(Process? process)
    {
        if (process is null) return null;
        try { return process.HasExited ? process.ExitCode : null; }
        catch (InvalidOperationException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>Port public thật của Owner (TCP listener dưới install root) — Release payload
    /// bind 8317, Debug bind 8417; test không phụ thuộc cấu hình publish.</summary>
    private static async Task<int> DiscoverOwnerPortAsync(ComponentUpdateFixture fixture)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            foreach (var process in Process.GetProcesses())
            {
                string? module = null;
                try { module = process.MainModule?.FileName; }
                catch
                {
                    // Process thoát giữa enumeration — bỏ qua lượt này.
                }
                if (module is null
                    || !module.StartsWith(fixture.InstallRoot, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Path.GetFileNameWithoutExtension(module),
                        "RouterBalancing.SocketOwner", StringComparison.OrdinalIgnoreCase))
                {
                    process.Dispose();
                    continue;
                }
                var port = LegacyProcessReadiness.GetListeningPorts(process.Id).FirstOrDefault();
                process.Dispose();
                if (port > 0) return port;
            }
            await Task.Delay(250);
        }

        throw new TimeoutException("Owner public listener was not found under the install root.");
    }

    private static ProcessStartInfo CreateRootStart(ComponentUpdateFixture fixture, string rootExecutable, int publicPort)
    {
        var start = fixture.CreateProcess(rootExecutable);
        start.Environment["ROUTER_BALANCING_LEGACY_MIGRATION_PORT"] = publicPort.ToString();
        start.Environment["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = PackageSignatureVerifier.ReleasePublicKeyBase64;
        return start;
    }

    /// <summary>Dừng toàn bộ process chạy từ fixture root (app/owner/keeper) trước second launch.</summary>
    private static async Task StopProcessesUnderAsync(string root)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            var victims = new List<int>();
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (process.MainModule?.FileName?.StartsWith(root, StringComparison.OrdinalIgnoreCase) == true)
                        victims.Add(process.Id);
                }
                catch
                {
                    // Process exits giữa enumeration và identity read — bỏ qua.
                }
                finally
                {
                    process.Dispose();
                }
            }
            if (victims.Count == 0) return;
            foreach (var pid in victims) await StopProcessAsync(pid);
        }
    }
}
