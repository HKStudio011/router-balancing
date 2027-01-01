using System.Diagnostics;
using RouterBalancing.Contracts.Readiness;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Update;
using RouterBalancing.Updater;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.SocketOwner.ControlPlane;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("RouterBalancing.Updater is only supported on Windows.");
    return 1;
}

if (args.Length > 0 && args[0] == "--supervise")
    return await SupervisedUpdateRunner.RunAsync(args);

if (args.Length > 0 && args[0] == "--component")
    return await ComponentUpdateRunner.RunAsync(args);

if (args.Length > 0 && args[0] == "--migrate-legacy")
    return await RunLegacyMigration(args);

if (args.Length > 0 && args[0] == "--generation")
    return await RunGeneration(args);

if (args is not ["--zip", _, "--pid", _, "--app-dir", _])
{
    Console.Error.WriteLine("Usage: RouterBalancing.Updater --zip <zip-path> --pid <parent-pid> --app-dir <app-directory>");
    _ = UpdaterShadowCleanup.Cleanup(AppContext.BaseDirectory, string.Empty, Console.Error.WriteLine);
    goto error;
}

var zipPath = args[1];
if (!int.TryParse(args[3], out var pid))
{
    Console.Error.WriteLine($"Invalid parent process id: {args[3]}");
    _ = UpdaterShadowCleanup.Cleanup(AppContext.BaseDirectory, args[5], Console.Error.WriteLine);
    goto error;
}
var appDir = args[5];

if (!File.Exists(zipPath))
{
    Console.Error.WriteLine($"Zip not found: {zipPath}");
    _ = UpdaterShadowCleanup.Cleanup(AppContext.BaseDirectory, appDir, Console.Error.WriteLine);
    goto error;
}

try
{
    var parent = Process.GetProcessById(pid);
    // 60s thay vì 30s: app MAUI Blazor Hybrid nặng hơn DMFT (WebView, JIT, flush tài nguyên)
    // nên cần thêm thời gian thoát — xem spec §10.
    if (!parent.WaitForExit(60_000))
    {
        Console.Error.WriteLine("Timed out waiting for parent process to exit");
        _ = UpdaterShadowCleanup.Cleanup(AppContext.BaseDirectory, appDir, Console.Error.WriteLine);
        goto error;
    }
}
// pid đã không còn (app thoát trước đó) — điều kiện chờ đạt được, tiếp tục.
catch (ArgumentException) { }

// Staging được tạo trong try và luôn dọn trong finally — kể cả khi abort trước
// khi đụng appDir, không để lại thư mục trích dở dưới %TEMP%.
string? stagingDir = null;
var applicationStarted = false;
try
{
    // 1. Trích zip sang staging — appDir chưa bị ghi gì, trích fail không để lại hỗn độn.
    stagingDir = UpdateStager.ExtractToStaging(zipPath);

    // 1b. Zip không phải bản self-contained → abort trước khi đụng appDir. Ghi đè zip
    //     FDD sẽ chuyển cài đặt sang framework-dependent giữa chừng: hostfxr self-contained
    //     cạnh exe lẫn lộn với runtime hệ thống → lỗi ".NET missing"/hostfxr khi khởi động.
    if (!UpdateStager.VerifySelfContained(stagingDir))
    {
        Console.Error.WriteLine(
            "Zip is not a self-contained build — update aborted, application folder untouched.");
        goto error;
    }

    // 1c. Diệt process mồ côi còn chạy từ appDir: sidecar Go (opencode-proxy) của
    //     phiên bản cũ không có kill-on-close job — app Quit nhưng orphan giữ lock
    //     file exe → WaitUntilWritable treo 60s rồi abort (bug 2026-10-16).
    AppDirProcessKiller.KillProcessesUnderDirectory(appDir, Environment.ProcessId, Console.WriteLine);

    // 2. Chờ mọi file đích hết lock. Vẫn lock sau timeout → chẩn đoán (file +
    //    locker) rồi abort với appDir nguyên vẹn (trước đây extract thẳng vào
    //    appDir dở dang giữa chừng làm lẫn runtime hai kiểu).
    var lockedFiles = UpdateStager.WaitUntilWritable(stagingDir, appDir, TimeSpan.FromSeconds(60));
    if (lockedFiles.Count > 0)
    {
        Console.Error.WriteLine(
            "Timed out waiting for application files to be released — update aborted, application folder untouched.");
        var report = LockDiagnostics.BuildReport(lockedFiles);
        Console.Error.WriteLine(report);
        LockDiagnostics.AppendToFile(report);
        goto error;
    }

    var exePath = Path.Combine(appDir, "router-balancing.exe");
    var swap = FlatUpdateSwap.Apply(stagingDir, appDir);
    Process? candidate = null;
    var readiness = AppReadinessLaunch.Create();
    try
    {
        var start = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = true,
            CreateNoWindow = true,
            WorkingDirectory = appDir
        };
        AppReadinessPipe.ConfigureForProcessStart(start, readiness);
        candidate = Process.Start(start)
            ?? throw new InvalidOperationException("Updated application could not be started.");
        applicationStarted = true;
        await AppReadinessPipe.WaitForAcknowledgementAsync(readiness, candidate, TimeSpan.FromSeconds(60));
    }
    catch (Exception startError)
    {
        Process? restored = null;
        try
        {
            if (candidate is { HasExited: false })
            {
                candidate.Kill(entireProcessTree: true);
                await candidate.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            swap.Rollback();
            var restoredStart = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = appDir
            };
            // Previous stable chỉ cần normal start + owned health; không bật CDP cho rollback.
            restored = Process.Start(restoredStart)
                ?? throw new InvalidOperationException("Previous application could not be restarted.");
            applicationStarted = true;
            await LegacyProcessReadiness.WaitAsync(restored, TimeSpan.FromSeconds(60), CancellationToken.None);
            swap.CompleteRollback();
        }
        catch (Exception rollbackError)
        {
            if (restored is { HasExited: false })
            {
                restored.Kill(entireProcessTree: true);
                await restored.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            try
            {
                swap.MarkRecoveryRequired(rollbackError.Message);
            }
            catch (Exception journalError)
            {
                throw new InvalidOperationException(
                    "Application rollback failed and its recovery journal could not be persisted.",
                    new AggregateException(startError, rollbackError, journalError));
            }
            throw new InvalidOperationException("Application start/readiness failed and rollback/restart also failed.",
                new AggregateException(startError, rollbackError));
        }
        finally
        {
            restored?.Dispose();
        }
        throw;
    }
    finally
    {
        candidate?.Dispose();
    }

    // Chỉ xóa backup/journal sau Dashboard readiness; process start không phải commit evidence.
    swap.Commit();
    try { File.Delete(zipPath); } catch { }
    try { Directory.Delete(stagingDir, recursive: true); } catch { }

    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Update failed: {SensitiveDataRedactor.Redact(ex.Message)}");
    if (!applicationStarted)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(appDir, "router-balancing.exe"),
                UseShellExecute = true,
                CreateNoWindow = true,
                WorkingDirectory = appDir
            });
        }
        catch (Exception restartError)
        {
            Console.Error.WriteLine($"Could not restart the current application: {SensitiveDataRedactor.Redact(restartError.Message)}");
        }
    }
    goto error;
}
finally
{
    if (!UpdaterShadowCleanup.Cleanup(AppContext.BaseDirectory, appDir, Console.Error.WriteLine))
        Console.Error.WriteLine("Updater self-cleanup skipped: not running from an isolated shadow directory.");
    if (stagingDir is not null && Directory.Exists(stagingDir))
    {
        try { Directory.Delete(stagingDir, recursive: true); } catch { }
    }
}

static async Task<int> RunLegacyMigration(string[] args)
{
    Process? owner = null;
    OwnerOutputBuffer? ownerOutput = null;
    var stateDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "router-balancing");
    try
    {
        var arguments = LegacyMigrationArguments.Parse(args);
        var values = arguments.Values;
        string Required(string name) => values.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value)
            ? value : throw new ArgumentException($"Missing {name} argument.");
        var legacyDirectory = Required("--legacy-dir");
        var generationDirectory = Required("--generation-dir");
        var package = Required("--package");
        var signature = Required("--signature");
        var publicKey = Required("--public-key");
        var port = int.Parse(Required("--port"));
        stateDirectory = values.TryGetValue("--state-directory", out var state)
            ? state : stateDirectory;
        var packageDirectory = Path.Combine(Directory.GetParent(generationDirectory)!.FullName, "packages");
        Directory.CreateDirectory(packageDirectory);
        var releaseId = Required("--release-id");
        var durableZip = Path.Combine(packageDirectory, releaseId + ".zip");
        var durableSignature = durableZip + ".sig";
        File.Copy(package, durableZip, overwrite: true);
        File.Copy(signature, durableSignature, overwrite: true);
        var coordinator = new LegacyMigrationCoordinator(legacyDirectory,
            Path.Combine(legacyDirectory, "router-balancing.exe"),
            new OwnerLaunchRecord(generationDirectory, durableZip, durableSignature, publicKey, port),
            stateDirectory);
        await new UnelevatedUpdateBroker().PrepareOwnerAsync(legacyDirectory, () => coordinator.MigrateAsync(async () =>
        {
            var ownerExe = Required("--owner-exe");
            var ownerStart = new ProcessStartInfo
            {
                FileName = ownerExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                Arguments = $"--generation-dir \"{generationDirectory}\" --package \"{durableZip}\" --signature \"{durableSignature}\" --public-key \"{publicKey}\" --port {port}",
            };
            LegacyMigrationProcessEnvironment.Configure(ownerStart, stateDirectory,
                Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY"));
            owner = Process.Start(ownerStart);
            if (owner is null) throw new InvalidOperationException("Socket Owner could not be started.");
            ownerOutput = new OwnerOutputBuffer(owner);
            var roleBootstrap = new OwnerRoleBootstrap(Path.Combine(stateDirectory, "runtime"));
            try
            {
                await MigrationOwnerHealth.WaitAsync(() =>
            {
                if (owner is { HasExited: true })
                {
                    CaptureOwnerOutput(owner, ownerOutput, stateDirectory);
                    return true;
                }
                return owner is null;
            }, async () =>
            {
                var connection = await roleBootstrap.ReadCurrentAsync(OwnerRole.Updater);
                using var client = new OwnerControlGrpcClient(connection);
                return await client.GetStatusAsync();
            }, releaseId, TimeSpan.FromMinutes(2), message =>
            {
                Directory.CreateDirectory(stateDirectory);
                File.AppendAllText(Path.Combine(stateDirectory, "legacy-owner-health.log"),
                    SensitiveDataRedactor.Redact(message) + Environment.NewLine);
            });
            }
            finally
            {
                ownerOutput.Dispose();
            }
        },
        _ => Task.CompletedTask,
        _ =>
        {
            try
            {
                LegacyMigrationRollback.Execute(arguments.DeferLegacyRestore,
                    () =>
                    {
                        try
                        {
                            if (owner is { HasExited: false })
                            {
                                owner.Kill(entireProcessTree: true);
                                if (!owner.WaitForExit(10_000))
                                    throw new TimeoutException("Owner process tree did not exit during rollback.");
                                CaptureOwnerOutput(owner, ownerOutput, stateDirectory);
                            }
                        }
                        finally
                        {
                            LegacyLaunchStateQuarantine.Quarantine(stateDirectory);
                        }
                    },
                    () =>
                    {
                        var legacyStart = new ProcessStartInfo
                        {
                            FileName = Path.Combine(legacyDirectory, "router-balancing.exe"),
                            WorkingDirectory = legacyDirectory,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                        };
                        LegacyMigrationProcessEnvironment.Configure(legacyStart, stateDirectory,
                            Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY"));
                        Process.Start(legacyStart);
                    });
            }
            catch (Exception ex)
            {
                throw new OwnerCleanupFailedException("Owner/candidate cleanup failed.", ex);
            }
            return Task.CompletedTask;
        }));
        return 0;
    }
    catch (Exception ex)
    {
        if (ex is OwnerCleanupFailedException || (owner is { HasExited: true } && owner.ExitCode == 3))
        {
            try
            {
                Directory.CreateDirectory(stateDirectory);
                File.WriteAllText(Path.Combine(stateDirectory, "legacy-owner-cleanup-required.json"),
                    $"Owner/candidate cleanup is not confirmed: {SensitiveDataRedactor.Redact(ex.Message)}");
            }
            catch (IOException)
            {
                // Cleanup failure vẫn phải trả exit 2; không biến log failure thành RolledBack.
            }
            Console.Error.WriteLine($"Legacy migration cleanup failed: {SensitiveDataRedactor.Redact(ex.Message)}");
            return 2;
        }
        Console.Error.WriteLine($"Legacy migration failed: {SensitiveDataRedactor.Redact(ex.Message)}");
        return 1;
    }
}

static void CaptureOwnerOutput(Process owner, OwnerOutputBuffer? output, string stateDirectory)
{
    try
    {
        Directory.CreateDirectory(stateDirectory);
        var content = $"ExitCode={owner.ExitCode}\n{SensitiveDataRedactor.Redact(output?.Snapshot() ?? "Output unavailable")}";
        File.WriteAllText(Path.Combine(stateDirectory, "legacy-owner-startup.log"), content);
    }
    catch (Exception ex) when (ex is IOException or InvalidOperationException)
    {
        // Owner process/output có thể đã đóng; cleanup outcome vẫn được ưu tiên.
    }
}

/// <summary>Generation mode chỉ verify/stage/rename; unelevated broker quyết định Owner prepare.</summary>
static async Task<int> RunGeneration(string[] args)
{
    string? staging = null;
    try
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 1; index < args.Length; index += 2)
        {
            if (index + 1 >= args.Length) throw new ArgumentException("Generation arguments are incomplete.");
            values.Add(args[index], args[index + 1]);
        }
        string Required(string name) => values.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value)
            ? value : throw new ArgumentException($"Missing {name} argument.");
        var zip = Required("--zip");
        var roleDirectory = values.GetValueOrDefault("--owner-role-directory");
        // Generation mode không có component journal; reporter riêng để supervisor idle-grace
        // vẫn thấy tiến trình ở các mốc verify/extract/commit/owner-prepare.
        var progress = roleDirectory is { Length: > 0 }
            ? UpdateProgressReporter.ForRoleDirectory(roleDirectory)
            : new UpdateProgressReporter();
        GenerationPackageValidator.ValidateSignature(zip, Required("--signature"), Required("--public-key"));
        progress.Report("GenerationSignatureVerified", new { component = "Generation" });
        staging = UpdateStager.ExtractToUniqueStaging(zip, Required("--staging-root"));
        progress.Report("GenerationExtracted", new { component = "Generation" });
        var releaseId = Required("--release-id");
        var generationsRoot = Required("--generations-root");
        var final = UpdateStager.CommitGeneration(staging, generationsRoot, releaseId, zip);
        progress.Report("GenerationCommitted", new { component = "Generation", releaseId });
        if (roleDirectory is { Length: > 0 })
        {
            var roleBootstrap = new OwnerRoleBootstrap(roleDirectory);
            var connection = await roleBootstrap.ReadCurrentAsync(OwnerRole.Updater);
            var packageDirectory = Path.Combine(generationsRoot, "packages");
            Directory.CreateDirectory(packageDirectory);
            var durableZip = Path.Combine(packageDirectory, releaseId + ".zip");
            var durableSignature = durableZip + ".sig";
            File.Copy(zip, durableZip, overwrite: true);
            File.Copy(Required("--signature"), durableSignature, overwrite: true);
            using var owner = new OwnerControlGrpcClient(connection);
            var broker = new UnelevatedUpdateBroker();
            await broker.PrepareOwnerAsync(final, () => owner.PrepareHandoffAsync(new PrepareHandoffRequest
            {
                ReleaseId = releaseId,
                FinalDirectory = final,
                PackagePath = durableZip,
                SignaturePath = durableSignature,
                PublicKeyBase64 = Required("--public-key"),
            }));
            progress.Report("OwnerPreparation", new { component = "Owner", releaseId });
        }
        Console.WriteLine(final);
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Generation staging failed: {SensitiveDataRedactor.Redact(ex.Message)}");
        return 1;
    }
    finally
    {
        if (staging is not null && Directory.Exists(staging))
        {
            try { Directory.Delete(staging, recursive: true); } catch { }
        }
    }
}

error:
    Console.Error.WriteLine("Update failed.");
    Console.WriteLine("Press Enter to exit...");
    Console.ReadLine();
    return 1;
