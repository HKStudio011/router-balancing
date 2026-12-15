using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RouterBalancing.Core.Update;

namespace router_balancing_test.Update;

public class GitHubAppUpdateServiceTests
{
    private const string ReleaseJson = """
        {
          "tag_name": "v1.2.3",
          "html_url": "https://github.com/HKStudio011/router-balancing/releases/tag/v1.2.3",
          "body": "Release notes",
          "assets": [
            {
              "name": "router-balancing-1.2.3-win-x64.zip",
              "browser_download_url": "https://github.com/HKStudio011/router-balancing/releases/download/v1.2.3/router-balancing-1.2.3-win-x64.zip"
            }
          ]
        }
        """;

    private const string ZipAssetName = "router-balancing-test-payload.zip";

    private static GitHubAppUpdateService ServiceWith(HttpMessageHandler handler, string currentVersion = "1.0.0.0",
        string? publicKeyBase64 = null, TimeSpan? httpTimeout = null)
    {
        var client = new HttpClient(handler, disposeHandler: false);
        if (httpTimeout is not null) client.Timeout = httpTimeout.Value;
        return new GitHubAppUpdateService(client, currentVersion, publicKeyBase64);
    }

    private static ReleaseInfo Release(string tag, params ReleaseAsset[] assets) =>
        new(tag, $"https://github.com/HKStudio011/router-balancing/releases/tag/{tag}", null, [.. assets]);

    private static ReleaseAsset Asset(string name) =>
        new(name, $"https://github.com/HKStudio011/router-balancing/releases/download/{name.Split("-win")[0]}/{name}");

    [Fact]
    public async Task CheckForUpdatesAsync_ReturnsRelease_WhenSuccess()
    {
        var service = ServiceWith(new JsonHandler(ReleaseJson));

        var release = await service.CheckForUpdatesAsync();

        Assert.NotNull(release);
        Assert.Equal("v1.2.3", release.TagName);
        Assert.Equal("https://github.com/HKStudio011/router-balancing/releases/tag/v1.2.3", release.HtmlUrl);
        Assert.Equal("Release notes", release.Body);
        var asset = Assert.Single(release.Assets);
        Assert.Equal("router-balancing-1.2.3-win-x64.zip", asset.Name);
        Assert.Equal(
            "https://github.com/HKStudio011/router-balancing/releases/download/v1.2.3/router-balancing-1.2.3-win-x64.zip",
            asset.BrowserDownloadUrl);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_ReturnsNull_WhenNonSuccess()
    {
        var service = ServiceWith(new StatusHandler(HttpStatusCode.InternalServerError));

        Assert.Null(await service.CheckForUpdatesAsync());
    }

    [Fact]
    public async Task CheckForUpdatesAsync_ReturnsNull_WhenNonJsonResponse()
    {
        // Spec §12: API trả HTML/gián đoạn (rate limit page, proxy error...) —
        // deserialize ném JsonException, service phải trả null chứ không ném ra caller.
        var service = ServiceWith(new JsonHandler("<html>gateway timeout</html>"));

        Assert.Null(await service.CheckForUpdatesAsync());
    }

    [Fact]
    public async Task CheckPreviousReleaseAsync_ReturnsCurrentReleaseWithZipAndSignature()
    {
        var current = Release("v1.12.4", Asset("router-balancing-v1.12.4-win.zip"),
            Asset("router-balancing-v1.12.4-win.zip.sig"));
        var handler = new PreviousReleaseHandler(JsonSerializer.Serialize(current));
        var service = ServiceWith(handler, "1.12.4.0");

        var release = await service.CheckPreviousReleaseAsync();

        Assert.NotNull(release);
        Assert.Equal("v1.12.4", release.TagName);
        Assert.Equal(2, handler.AssetRequests.Count);
        Assert.All(handler.AssetRequests, request => Assert.Equal(HttpMethod.Head, request.Method));
    }

    [Fact]
    public async Task CheckPreviousReleaseAsync_MissingSignature_ReturnsNullInsteadOfFallingBack()
    {
        var previous = Release("v1.12.4", Asset("router-balancing-v1.12.4-win.zip"));
        var handler = new PreviousReleaseHandler(JsonSerializer.Serialize(previous));
        var service = ServiceWith(handler, "1.12.4.0");

        Assert.Null(await service.CheckPreviousReleaseAsync());
    }

    [Fact]
    public async Task CheckPreviousReleaseAsync_CurrentTagMissing_ReturnsNull()
    {
        var handler = new PreviousReleaseHandler("{}", releaseMissing: true);
        var service = ServiceWith(handler, "1.12.4.0");

        Assert.Null(await service.CheckPreviousReleaseAsync());
    }

    [Fact]
    public async Task CheckPreviousReleaseAsync_AssetUnavailable_ReturnsNull()
    {
        var previous = Release("v1.12.4", Asset("router-balancing-v1.12.4-win.zip"),
            Asset("router-balancing-v1.12.4-win.zip.sig"));
        var handler = new PreviousReleaseHandler(JsonSerializer.Serialize(previous),
            failSignature: true);
        var service = ServiceWith(handler, "1.12.4.0");

        Assert.Null(await service.CheckPreviousReleaseAsync());
    }

    [Fact]
    public async Task CheckForUpdatesAsync_CallerCancelsHeaders_Throws()
    {
        var handler = new BlockingHeaderHandler();
        var service = ServiceWith(handler);
        using var cancellation = new CancellationTokenSource();
        var check = service.CheckForUpdatesAsync(cancellation.Token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => check.WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            handler.Allow.TrySetResult();
            try { await check; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task CheckForUpdatesAsync_CallerCancelsBodyRead_Throws()
    {
        var content = new BlockingContent();
        var service = ServiceWith(new StaticContentHandler(content));
        using var cancellation = new CancellationTokenSource();
        var check = service.CheckForUpdatesAsync(cancellation.Token);
        await content.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => check.WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            content.Allow.TrySetResult();
            try { await check; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public void IsUpdateAvailable_True_WhenTagNewer()
    {
        var service = ServiceWith(new JsonHandler("{}"), "1.0.0.0");

        Assert.True(service.IsUpdateAvailable(Release("v1.0.1")));
    }

    [Fact]
    public void IsUpdateAvailable_False_WhenEqualOrOlder()
    {
        var service = ServiceWith(new JsonHandler("{}"), "1.0.0.0");

        Assert.False(service.IsUpdateAvailable(Release("1.0.0.0")));
        // Ít thành phần hơn nhưng bằng sau khi pad 0 — 1.0 ≡ 1.0.0.0
        Assert.False(service.IsUpdateAvailable(Release("v1.0")));
        Assert.False(service.IsUpdateAvailable(Release("v0.9.9")));
    }

    [Fact]
    public void IsUpdateAvailable_True_WhenTagShorter_Padded()
    {
        var service = ServiceWith(new JsonHandler("{}"), "1.0.9.0");

        Assert.True(service.IsUpdateAvailable(Release("v1.1")));
    }

    [Fact]
    public async Task DownloadUpdateAsync_WritesZipAndSignature_AndReportsProgress()
    {
        // 30 bytes, chunk 10 → đúng 3 lần đọc, progress tăng dần 33/66/100
        var payload = "0123456789ABCDEFGHIJ0123456789"u8.ToArray();
        using var key = new TestSigningKey();
        var release = SignedRelease(payload, key, out var signatureBase64);
        var service = ServiceWith(new SignedZipHandler(payload, signatureBase64, chunkSize: 10),
            publicKeyBase64: key.PublicKeyBase64);
        var progress = new RecordingProgress();

        var path = await service.DownloadUpdateAsync(release, progress);

        try
        {
            Assert.NotNull(path);
            Assert.True(File.Exists(path));
            Assert.Equal(payload, await File.ReadAllBytesAsync(path));
            Assert.Equal(path, service.DownloadedZipPath);
            Assert.NotNull(service.DownloadedSignaturePath);
            Assert.True(File.Exists(service.DownloadedSignaturePath));
            Assert.Equal(signatureBase64, await File.ReadAllTextAsync(service.DownloadedSignaturePath));
            Assert.Equal([33, 66, 100], progress.Reports);
        }
        finally
        {
            if (path is not null)
            {
                File.Delete(path);
            }
            if (service.DownloadedSignaturePath is not null)
            {
                File.Delete(service.DownloadedSignaturePath);
            }
        }
    }

    [Fact]
    public async Task DownloadUpdateAsync_SlowProgressBeyondClientTotalTimeout_StillCompletes()
    {
        // Sáu chunk đều có byte mới nhưng tổng thởi gian vượt HttpClient.Timeout: không được cắt oan download đang sống.
        var payload = "abcdef"u8.ToArray();
        using var key = new TestSigningKey();
        var release = SignedRelease(payload, key, out var signatureBase64);
        using var server = new ThrottledDownloadServer(payload, signatureBase64, chunkSize: 1,
            chunkDelay: TimeSpan.FromMilliseconds(40));
        release = server.Release();
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(100) };
        var service = new GitHubAppUpdateService(http, "1.0.0.0", key.PublicKeyBase64);

        var path = await service.DownloadUpdateAsync(release, null).WaitAsync(TimeSpan.FromSeconds(2));

        try
        {
            Assert.NotNull(path);
            Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            if (path is not null) File.Delete(path);
            if (service.DownloadedSignaturePath is not null) File.Delete(service.DownloadedSignaturePath);
        }
    }

    [Fact]
    public async Task DownloadUpdateAsync_ContentEndsBeforeDeclaredLength_RejectsIncompleteFile()
    {
        var payload = "truncated"u8.ToArray();
        using var key = new TestSigningKey();
        var release = SignedRelease(payload, key, out var signatureBase64);
        var service = ServiceWith(new SignedZipHandler(payload, signatureBase64,
                contentLengthOverride: payload.Length + 1), publicKeyBase64: key.PublicKeyBase64);

        var path = await service.DownloadUpdateAsync(release, null);

        Assert.Null(path);
        Assert.Null(service.DownloadedZipPath);
        Assert.Equal("Incomplete update download: expected 10 bytes, received 9.", service.LastDownloadError);
    }

    [Fact]
    public async Task DownloadUpdateAsync_NetworkStallsAfterProgress_IdleWatchdogTerminatesAttempt()
    {
        var payload = "abcdef"u8.ToArray();
        using var key = new TestSigningKey();
        var signatureBase64 = key.SignToBase64(payload);
        using var server = new ThrottledDownloadServer(payload, signatureBase64, chunkSize: 1,
            chunkDelay: TimeSpan.Zero, stallAfterChunks: 1);
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(100) };
        var service = new GitHubAppUpdateService(http, "1.0.0.0", key.PublicKeyBase64,
            downloadIdleTimeout: TimeSpan.FromMilliseconds(50), downloadRetryDelay: TimeSpan.Zero);

        var download = service.DownloadUpdateAsync(server.Release(), null);
        var completed = await Task.WhenAny(download, Task.Delay(TimeSpan.FromMilliseconds(500)));

        Assert.Same(download, completed);
        Assert.Null(await download);
    }

    [Fact]
    public async Task DownloadUpdateAsync_CallerCancels_StopsNetworkReadPromptly()
    {
        var payload = "abcdef"u8.ToArray();
        using var key = new TestSigningKey();
        var signatureBase64 = key.SignToBase64(payload);
        using var server = new ThrottledDownloadServer(payload, signatureBase64, chunkSize: 1,
            chunkDelay: TimeSpan.Zero, stallAfterChunks: 1);
        using var http = new HttpClient();
        var service = new GitHubAppUpdateService(http, "1.0.0.0", key.PublicKeyBase64,
            downloadIdleTimeout: TimeSpan.FromMinutes(1));
        using var cancellation = new CancellationTokenSource();

        var download = service.DownloadUpdateAsync(server.Release(), null, cancellation.Token);
        await server.FirstChunkSent.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        var path = await download.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Null(path);
        Assert.Null(service.DownloadedZipPath);
    }

    [Fact]
    public async Task DownloadUpdateAsync_ConnectionDrops_ResumesRemainingBytesWithRange()
    {
        var payload = "0123456789"u8.ToArray();
        using var key = new TestSigningKey();
        using var server = new ResumeDownloadServer(payload, key.SignToBase64(payload));
        using var http = new HttpClient();
        var service = new GitHubAppUpdateService(http, "1.0.0.0", key.PublicKeyBase64,
            downloadIdleTimeout: TimeSpan.FromSeconds(1), downloadRetryDelay: TimeSpan.Zero);

        var path = await service.DownloadUpdateAsync(server.Release(), null);

        try
        {
            Assert.NotNull(path);
            Assert.Equal(payload, await File.ReadAllBytesAsync(path));
            Assert.Equal(2, server.ZipRequests);
            Assert.Equal("bytes=3-", server.RangeHeaders[1]);
            Assert.Equal("\"v1\"", server.IfRangeHeaders[1]);
        }
        finally
        {
            if (path is not null) File.Delete(path);
            if (service.DownloadedSignaturePath is not null) File.Delete(service.DownloadedSignaturePath);
        }
    }

    [Fact]
    public async Task DownloadUpdateAsync_ServerIgnoresRange_RestartsInsteadOfAppending()
    {
        var payload = "0123456789"u8.ToArray();
        using var key = new TestSigningKey();
        using var server = new ResumeDownloadServer(payload, key.SignToBase64(payload), ignoreRange: true);
        using var http = new HttpClient();
        var service = new GitHubAppUpdateService(http, "1.0.0.0", key.PublicKeyBase64,
            downloadIdleTimeout: TimeSpan.FromSeconds(1), downloadRetryDelay: TimeSpan.Zero);

        var path = await service.DownloadUpdateAsync(server.Release(), null);

        try
        {
            Assert.NotNull(path);
            Assert.Equal(payload, await File.ReadAllBytesAsync(path));
            Assert.Equal(2, server.ZipRequests);
        }
        finally
        {
            if (path is not null) File.Delete(path);
            if (service.DownloadedSignaturePath is not null) File.Delete(service.DownloadedSignaturePath);
        }
    }

    [Fact]
    public async Task DownloadUpdateAsync_ValidatorChangesDuringResume_DiscardsPartialAndRestarts()
    {
        var payload = "0123456789"u8.ToArray();
        using var key = new TestSigningKey();
        using var server = new ResumeDownloadServer(payload, key.SignToBase64(payload), changeValidator: true);
        using var http = new HttpClient();
        var service = new GitHubAppUpdateService(http, "1.0.0.0", key.PublicKeyBase64,
            downloadIdleTimeout: TimeSpan.FromSeconds(1), downloadRetryDelay: TimeSpan.Zero);

        var path = await service.DownloadUpdateAsync(server.Release(), null);

        try
        {
            Assert.NotNull(path);
            Assert.Equal(payload, await File.ReadAllBytesAsync(path));
            Assert.Equal(3, server.ZipRequests);
            Assert.Null(server.RangeHeaders[2]);
        }
        finally
        {
            if (path is not null) File.Delete(path);
            if (service.DownloadedSignaturePath is not null) File.Delete(service.DownloadedSignaturePath);
        }
    }

    [Fact]
    public async Task DownloadUpdateAsync_ReturnsNull_WhenSignatureAssetMissing()
    {
        // Fail-closed: release không có file .sig → không tin được zip, từ chối ngay lúc tải
        var payload = "PK-zip"u8.ToArray();
        using var key = new TestSigningKey();
        var release = Release("v1.2.3", new ReleaseAsset(ZipAssetName, "https://example.com/payload.zip"));
        var service = ServiceWith(new SignedZipHandler(payload, signatureBase64: null), publicKeyBase64: key.PublicKeyBase64);

        Assert.Null(await service.DownloadUpdateAsync(release, null));
        Assert.Null(service.DownloadedZipPath);
    }

    [Fact]
    public async Task InstallUpdateAsync_FalseAndDeletesZip_WhenSignatureInvalid()
    {
        // Threat model: zip bị tamper hoặc ký sai key — verify fail → không khởi động updater, xóa zip rác
        var payload = "PK-zip"u8.ToArray();
        using var key = new TestSigningKey();
        using var otherKey = new TestSigningKey();
        var release = SignedRelease(payload, key, out var signatureBase64);
        var service = ServiceWith(new SignedZipHandler(payload, signatureBase64),
            publicKeyBase64: otherKey.PublicKeyBase64);
        var downloaded = await service.DownloadUpdateAsync(release, null);

        try
        {
            Assert.NotNull(downloaded);

            Assert.False(await service.InstallUpdateAsync());
            Assert.Null(service.DownloadedZipPath);
            Assert.False(File.Exists(downloaded));
        }
        finally
        {
            if (downloaded is not null)
            {
                File.Delete(downloaded);
            }
            if (service.DownloadedSignaturePath is not null)
            {
                File.Delete(service.DownloadedSignaturePath);
            }
        }
    }

    [Fact]
    public async Task InstallUpdateAsync_False_WhenUpdaterMissing()
    {
        // Sanity: test bin không được có sẵn updater — nếu có thì nhánh "missing" không còn đúng
        Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "RouterBalancing.Updater.exe")));

        var payload = "PK-zip"u8.ToArray();
        using var key = new TestSigningKey();
        var release = SignedRelease(payload, key, out var signatureBase64);
        var service = ServiceWith(new SignedZipHandler(payload, signatureBase64),
            publicKeyBase64: key.PublicKeyBase64);
        var downloaded = await service.DownloadUpdateAsync(release, null);

        try
        {
            Assert.NotNull(downloaded);

            // Signature hợp lệ → vượt qua verify, fail ở bước thiếu updater → false
            Assert.False(await service.InstallUpdateAsync());
        }
        finally
        {
            if (downloaded is not null)
            {
                File.Delete(downloaded);
            }
            if (service.DownloadedSignaturePath is not null)
            {
                File.Delete(service.DownloadedSignaturePath);
            }
        }
    }

    [Fact]
    public void BuildUpdaterStartInfo_UsesArgumentList_AndKeepsTrailingBackslash()
    {
        // Simulate AppContext.BaseDirectory — luôn kết thúc bằng '\'
        const string zipPath = @"C:\Temp\RouterBalancing_Update\app.zip";
        const string appDir = @"C:\Program Files\RouterBalancing\net10.0\";

        var psi = GitHubAppUpdateService.BuildUpdaterStartInfo(zipPath, 1234, appDir);

        // Sequence đúng contract parser của updater: [--zip, zip, --pid, pid, --app-dir, dir]
        Assert.Equal(
            new[] { "--zip", zipPath, "--pid", "1234", "--app-dir", appDir },
            psi.ArgumentList);

        // Regression: '\' cuối phải giữ nguyên verbatim — chuỗi Arguments thủ công
        // sẽ bị Windows parse là escape dấu quote và updater nhận arg có ký tự '"'.
        Assert.EndsWith(@"\", psi.ArgumentList[^1]);
        Assert.Equal(string.Empty, psi.Arguments);
        Assert.True(psi.UseShellExecute);
    }

    [Fact]
    public void PrepareUpdaterShadowCopy_CopiesRuntimeFiles_SkipsPdbAndAppFiles()
    {
        var appDir = Path.Combine(Path.GetTempPath(), "rb-updater-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(appDir);
        try
        {
            File.WriteAllText(Path.Combine(appDir, "RouterBalancing.Updater.exe"), "exe");
            File.WriteAllText(Path.Combine(appDir, "RouterBalancing.Updater.dll"), "dll");
            File.WriteAllText(Path.Combine(appDir, "RouterBalancing.Updater.deps.json"), "{}");
            File.WriteAllText(Path.Combine(appDir, "RouterBalancing.Updater.runtimeconfig.json"), "{}");
            File.WriteAllText(Path.Combine(appDir, "RouterBalancing.Updater.pdb"), "pdb");
            File.WriteAllText(Path.Combine(appDir, "router-balancing.exe"), "app");

            var shadow = GitHubAppUpdateService.PrepareUpdaterShadowCopy(appDir);

            try
            {
                Assert.NotNull(shadow);
                Assert.True(File.Exists(Path.Combine(shadow, "RouterBalancing.Updater.exe")));
                Assert.True(File.Exists(Path.Combine(shadow, "RouterBalancing.Updater.dll")));
                Assert.True(File.Exists(Path.Combine(shadow, "RouterBalancing.Updater.deps.json")));
                Assert.True(File.Exists(Path.Combine(shadow, "RouterBalancing.Updater.runtimeconfig.json")));
                Assert.False(File.Exists(Path.Combine(shadow, "RouterBalancing.Updater.pdb")));
                Assert.False(File.Exists(Path.Combine(shadow, "router-balancing.exe")));
            }
            finally
            {
                if (shadow is not null)
                {
                    Directory.Delete(shadow, recursive: true);
                }
            }
        }
        finally
        {
            Directory.Delete(appDir, recursive: true);
        }
    }

    [Fact]
    public void PrepareUpdaterShadowCopy_ReturnsNull_WhenUpdaterFilesMissing()
    {
        var appDir = Path.Combine(Path.GetTempPath(), "rb-updater-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(appDir);
        try
        {
            File.WriteAllText(Path.Combine(appDir, "router-balancing.exe"), "app");

            Assert.Null(GitHubAppUpdateService.PrepareUpdaterShadowCopy(appDir));
        }
        finally
        {
            Directory.Delete(appDir, recursive: true);
        }
    }

    [Fact]
    public void PrepareUpdaterShadowCopy_CopiesSelfContainedRuntime_Files()
    {
        // Regression hostpolicy.dll (Event 1023): updater là self-contained — chạy từ
        // shadow dir phải có đủ runtime files (liệt kê trong deps.json) + host binaries,
        // nếu không host chết trước khi managed code chạy (console flash, không lỗi).
        var appDir = Path.Combine(Path.GetTempPath(), "rb-updater-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(appDir);
        try
        {
            File.WriteAllText(Path.Combine(appDir, "RouterBalancing.Updater.exe"), "exe");
            File.WriteAllText(Path.Combine(appDir, "RouterBalancing.Updater.dll"), "dll");
            File.WriteAllText(Path.Combine(appDir, "RouterBalancing.Updater.runtimeconfig.json"), "{}");
            File.WriteAllText(Path.Combine(appDir, "RouterBalancing.Updater.deps.json"), """
                {
                  "targets": {
                    ".NETCoreApp,Version=v10.0": { },
                    ".NETCoreApp,Version=v10.0/win-x64": {
                      "RouterBalancing.Updater/1.0.0": {
                        "runtime": { "RouterBalancing.Updater.dll": { } }
                      },
                      "runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.12": {
                        "runtime": { "System.Fake.Runtime.dll": { } },
                        "native": { "coreclr.dll": { } }
                      }
                    }
                  }
                }
                """);

            // Runtime + host files mà self-contained host cần cạnh exe
            File.WriteAllText(Path.Combine(appDir, "System.Fake.Runtime.dll"), "rt");
            File.WriteAllText(Path.Combine(appDir, "coreclr.dll"), "native");
            File.WriteAllText(Path.Combine(appDir, "hostfxr.dll"), "host");
            File.WriteAllText(Path.Combine(appDir, "hostpolicy.dll"), "host");

            // Payload app chính — KHÔNG được copy vào shadow
            File.WriteAllText(Path.Combine(appDir, "router-balancing.exe"), "app");
            File.WriteAllText(Path.Combine(appDir, "RouterBalancing.Core.dll"), "core");

            var shadow = GitHubAppUpdateService.PrepareUpdaterShadowCopy(appDir);

            try
            {
                Assert.NotNull(shadow);
                Assert.True(File.Exists(Path.Combine(shadow, "RouterBalancing.Updater.exe")));
                Assert.True(File.Exists(Path.Combine(shadow, "System.Fake.Runtime.dll")));
                Assert.True(File.Exists(Path.Combine(shadow, "coreclr.dll")));
                Assert.True(File.Exists(Path.Combine(shadow, "hostfxr.dll")));
                Assert.True(File.Exists(Path.Combine(shadow, "hostpolicy.dll")));
                Assert.False(File.Exists(Path.Combine(shadow, "router-balancing.exe")));
                Assert.False(File.Exists(Path.Combine(shadow, "RouterBalancing.Core.dll")));
            }
            finally
            {
                if (shadow is not null)
                {
                    Directory.Delete(shadow, recursive: true);
                }
            }
        }
        finally
        {
            Directory.Delete(appDir, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadUpdateAsync_ConcurrentRuns_UseSeparatePackagePaths()
    {
        var payload = "0123456789ABCDEFGHIJ0123456789"u8.ToArray();
        using var key = new TestSigningKey();
        var release = SignedRelease(payload, key, out var signatureBase64);
        var service = ServiceWith(new SignedZipHandler(payload, signatureBase64),
            publicKeyBase64: key.PublicKeyBase64);

        var paths = await Task.WhenAll(
            service.DownloadUpdateAsync(release, null),
            service.DownloadUpdateAsync(release, null));

        try
        {
            Assert.NotEqual(paths[0], paths[1]);
            Assert.All(paths, path => Assert.True(File.Exists(path)));
        }
        finally
        {
            foreach (var path in paths.Where(path => path is not null)
                .Select(path => Path.GetDirectoryName(path)!)
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DownloadUpdateAsync_FailureAfterSuccess_DoesNotDeletePreviousSuccessfulDownload()
    {
        // 30 bytes / chunk 10: attempt 1 tải trọn zip + sig; attempt 2 ghi zip rồi ném IOException giữa chừng
        var payload = "0123456789ABCDEFGHIJ0123456789"u8.ToArray();
        using var key = new TestSigningKey();
        var release = SignedRelease(payload, key, out var signatureBase64);
        var service = ServiceWith(new GoodThenFailMidstreamHandler(payload, signatureBase64, chunkSize: 10, succeedBeforeFail: 2),
            publicKeyBase64: key.PublicKeyBase64);

        var firstPath = await service.DownloadUpdateAsync(release, null);

        Assert.NotNull(firstPath);
        Assert.True(File.Exists(firstPath));
        Assert.Equal(firstPath, service.DownloadedZipPath);

        var secondResult = await service.DownloadUpdateAsync(release, null);

        try
        {
            // Attempt 2 fail giữa chừng: path không được trỏ tới zip truncated, file rác phải bị xóa
            Assert.Null(secondResult);
            Assert.Null(service.DownloadedZipPath);
            Assert.True(File.Exists(firstPath),
                "A later failed run must not delete the earlier successful package.");
        }
        finally
        {
            if (firstPath is not null && Directory.Exists(Path.GetDirectoryName(firstPath)))
            {
                Directory.Delete(Path.GetDirectoryName(firstPath)!, recursive: true);
            }
            if (service.DownloadedSignaturePath is not null)
            {
                File.Delete(service.DownloadedSignaturePath);
            }
        }
    }

    /// <summary>
    /// Release có cả zip lẫn file .sig cạnh nhau (đúng cấu trúc release thật);
    /// chữ ký được tạo bởi <paramref name="key"/> — test nào cần sai key tự ký bằng keypair khác.
    /// </summary>
    private static ReleaseInfo SignedRelease(byte[] payload, TestSigningKey key, out string signatureBase64)
    {
        signatureBase64 = key.SignToBase64(payload);
        return Release("v1.2.3",
            new ReleaseAsset(ZipAssetName, "https://example.com/payload.zip"),
            new ReleaseAsset(ZipAssetName + ".sig", "https://example.com/payload.zip.sig"));
    }

    // ===== HTTP doubles (pattern FreeModelSyncServiceTests) =====

    private sealed class PreviousReleaseHandler(string releasesJson, bool releaseMissing = false,
        bool failSignature = false) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url)> AssetRequests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("/releases/tags/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(releaseMissing
                    ? HttpStatusCode.NotFound
                    : HttpStatusCode.OK)
                {
                    Content = new StringContent(releasesJson),
                });
            }
            AssetRequests.Add((request.Method, url));
            var status = failSignature && url.EndsWith(".sig", StringComparison.Ordinal)
                ? HttpStatusCode.NotFound
                : HttpStatusCode.OK;
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    private sealed class JsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
    }

    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{}") });
    }

    /// <summary>
    /// Route theo URL: request .sig trả chữ ký Base64, còn lại trả payload zip theo chunk
    /// (để test progress nhiều lần thay vì 1 lần đọc trọn vẹn).
    /// <paramref name="signatureBase64"/> null mô phỏng release không có file chữ ký (404).
    /// </summary>
    private sealed class SignedZipHandler(byte[] payload, string? signatureBase64, int chunkSize = 81920,
        long? contentLengthOverride = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (IsSignatureRequest(request))
            {
                return Task.FromResult(signatureBase64 is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(signatureBase64) });
            }

            var content = new StreamContent(new ChunkedStream(payload, chunkSize));
            content.Headers.ContentLength = contentLengthOverride ?? payload.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private static bool IsSignatureRequest(HttpRequestMessage request) =>
        request.RequestUri is { AbsolutePath: var path } &&
        path.EndsWith(".sig", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Lần tải zip đầu trả payload bình thường; các lần tải zip sau trả stream ném lỗi giữa chừng
    /// (mất mạng). Chữ ký .sig luôn trả bình thường.
    /// </summary>
    private sealed class GoodThenFailMidstreamHandler(byte[] payload, string? signatureBase64, int chunkSize,
        int succeedBeforeFail) : HttpMessageHandler
    {
        private int _zipCalls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (IsSignatureRequest(request))
            {
                return Task.FromResult(signatureBase64 is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(signatureBase64) });
            }

            _zipCalls++;
            Stream stream = _zipCalls == 1
                ? new ChunkedStream(payload, chunkSize)
                : new FailAfterChunksStream(payload, chunkSize, succeedBeforeFail);
            var content = new StreamContent(stream);
            content.Headers.ContentLength = payload.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    /// <summary>Trả <paramref name="succeedBeforeFail"/> chunk đầu rồi ném IOException — mô phỏng mất mạng giữa chừng.</summary>
    private sealed class FailAfterChunksStream(byte[] data, int chunkSize, int succeedBeforeFail) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        private int _reads;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            MaybeFail();
            return _inner.Read(buffer, offset, Math.Min(count, chunkSize));
        }

        public override int Read(Span<byte> buffer)
        {
            MaybeFail();
            return _inner.Read(buffer[..Math.Min(buffer.Length, chunkSize)]);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            MaybeFail();
            return _inner.ReadAsync(buffer, offset, Math.Min(count, chunkSize), ct);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            MaybeFail();
            return _inner.ReadAsync(buffer[..Math.Min(buffer.Length, chunkSize)], ct);
        }

        private void MaybeFail()
        {
            if (_reads++ >= succeedBeforeFail)
            {
                throw new IOException("Simulated connection reset mid-download.");
            }
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ChunkedStream(byte[] data, int chunkSize) : Stream
    {
        private readonly MemoryStream _inner = new(data);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            _inner.Read(buffer, offset, Math.Min(count, chunkSize));

        public override int Read(Span<byte> buffer) =>
            _inner.Read(buffer[..Math.Min(buffer.Length, chunkSize)]);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            _inner.ReadAsync(buffer, offset, Math.Min(count, chunkSize), ct);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            _inner.ReadAsync(buffer[..Math.Min(buffer.Length, chunkSize)], ct);

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BlockingHeaderHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Allow { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            var blocked = Task.Delay(Timeout.Infinite, cancellationToken);
            await (await Task.WhenAny(Allow.Task, blocked));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ReleaseJson),
            };
        }
    }

    private sealed class StaticContentHandler(HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    private sealed class BlockingContent : HttpContent
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Allow { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            var blocked = Task.Delay(Timeout.Infinite, cancellationToken);
            await (await Task.WhenAny(Allow.Task, blocked));
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(ReleaseJson));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class ThrottledDownloadServer : IDisposable
    {
        private readonly byte[] _payload;
        private readonly string _signature;
        private readonly int _chunkSize;
        private readonly TimeSpan _chunkDelay;
        private readonly int? _stallAfterChunks;
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _shutdown = new();
        private readonly Task _serve;
        private readonly TaskCompletionSource _firstChunkSent = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task FirstChunkSent => _firstChunkSent.Task;

        public ThrottledDownloadServer(byte[] payload, string signature, int chunkSize, TimeSpan chunkDelay,
            int? stallAfterChunks = null)
        {
            _payload = payload;
            _signature = signature;
            _chunkSize = chunkSize;
            _chunkDelay = chunkDelay;
            _stallAfterChunks = stallAfterChunks;
            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            BaseAddress = new Uri($"http://127.0.0.1:{port}/");
            _listener.Prefixes.Add(BaseAddress.ToString());
            _listener.Start();
            _serve = Task.Run(ServeAsync);
        }

        private Uri BaseAddress { get; }

        public ReleaseInfo Release() => new("v1.2.3", "https://example.com/release", null,
        [
            new ReleaseAsset(ZipAssetName, new Uri(BaseAddress, "payload.zip").ToString()),
            new ReleaseAsset(ZipAssetName + ".sig", new Uri(BaseAddress, "payload.zip.sig").ToString()),
        ]);

        private async Task ServeAsync()
        {
            try
            {
                while (_listener.IsListening)
                {
                    var context = await _listener.GetContextAsync();
                    try
                    {
                        if (context.Request.Url?.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal) == true)
                        {
                            var bytes = System.Text.Encoding.ASCII.GetBytes(_signature);
                            context.Response.ContentLength64 = bytes.Length;
                            await context.Response.OutputStream.WriteAsync(bytes);
                        }
                        else
                        {
                            context.Response.ContentLength64 = _payload.Length;
                            for (var offset = 0; offset < _payload.Length; offset += _chunkSize)
                            {
                                var count = Math.Min(_chunkSize, _payload.Length - offset);
                                await context.Response.OutputStream.WriteAsync(_payload.AsMemory(offset, count));
                                await context.Response.OutputStream.FlushAsync();
                                _firstChunkSent.TrySetResult();
                                if (_stallAfterChunks == offset / _chunkSize + 1)
                                    await Task.Delay(Timeout.Infinite, _shutdown.Token);
                                await Task.Delay(_chunkDelay, _shutdown.Token);
                            }
                        }
                        context.Response.Close();
                    }
                    catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
                    {
                        context.Response.Abort();
                    }
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or OperationCanceledException)
            {
                // Test teardown hoặc client timeout đóng listener/connection.
            }
        }

        public void Dispose()
        {
            _shutdown.Cancel();
            _listener.Close();
            try { _serve.Wait(TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
            _shutdown.Dispose();
        }
    }

    private sealed class ResumeDownloadServer : IDisposable
    {
        private readonly byte[] _payload;
        private readonly string _signature;
        private readonly bool _ignoreRange;
        private readonly bool _changeValidator;
        private readonly HttpListener _listener = new();
        private readonly Task _serve;

        public ResumeDownloadServer(byte[] payload, string signature, bool ignoreRange = false, bool changeValidator = false)
        {
            _payload = payload;
            _signature = signature;
            _ignoreRange = ignoreRange;
            _changeValidator = changeValidator;
            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            BaseAddress = new Uri($"http://127.0.0.1:{port}/");
            _listener.Prefixes.Add(BaseAddress.ToString());
            _listener.Start();
            _serve = Task.Run(ServeAsync);
        }

        private Uri BaseAddress { get; }
        public int ZipRequests { get; private set; }
        public List<string?> RangeHeaders { get; } = [];
        public List<string?> IfRangeHeaders { get; } = [];

        public ReleaseInfo Release() => new("v1.2.3", "https://example.com/release", null,
        [
            new ReleaseAsset(ZipAssetName, new Uri(BaseAddress, "payload.zip").ToString()),
            new ReleaseAsset(ZipAssetName + ".sig", new Uri(BaseAddress, "payload.zip.sig").ToString()),
        ]);

        private async Task ServeAsync()
        {
            try
            {
                while (_listener.IsListening)
                {
                    var context = await _listener.GetContextAsync();
                    if (context.Request.Url?.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal) == true)
                    {
                        var bytes = System.Text.Encoding.ASCII.GetBytes(_signature);
                        context.Response.ContentLength64 = bytes.Length;
                        await context.Response.OutputStream.WriteAsync(bytes);
                        context.Response.Close();
                        continue;
                    }

                    ZipRequests++;
                    RangeHeaders.Add(context.Request.Headers["Range"]);
                    IfRangeHeaders.Add(context.Request.Headers["If-Range"]);
                    try
                    {
                        if (ZipRequests == 1)
                        {
                            context.Response.AddHeader("ETag", "\"v1\"");
                            context.Response.ContentLength64 = _payload.Length;
                            await context.Response.OutputStream.WriteAsync(_payload.AsMemory(0, 3));
                            await context.Response.OutputStream.FlushAsync();
                            context.Response.Abort();
                            continue;
                        }

                        if (_ignoreRange || (_changeValidator && ZipRequests >= 3))
                        {
                            await WriteResponseAsync(context, 200, 0, _changeValidator ? "v2" : "v1");
                        }
                        else
                        {
                            await WriteResponseAsync(context, 206, 3, _changeValidator ? "v2" : "v1");
                        }
                    }
                    catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
                    {
                        context.Response.Abort();
                    }
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                // Test teardown.
            }
        }

        private async Task WriteResponseAsync(HttpListenerContext context, int statusCode, int offset, string validator)
        {
            context.Response.StatusCode = statusCode;
            context.Response.AddHeader("ETag", $"\"{validator}\"");
            context.Response.AddHeader("Accept-Ranges", "bytes");
            if (statusCode == 206)
                context.Response.AddHeader("Content-Range", $"bytes {offset}-{_payload.Length - 1}/{_payload.Length}");
            context.Response.ContentLength64 = _payload.Length - offset;
            await context.Response.OutputStream.WriteAsync(_payload.AsMemory(offset));
            context.Response.Close();
        }

        public void Dispose()
        {
            _listener.Close();
            try { _serve.Wait(TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
        }
    }

    private sealed class RecordingProgress : IProgress<int>
    {
        public List<int> Reports { get; } = [];

        public void Report(int value) => Reports.Add(value);
    }
}
