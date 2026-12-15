using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using RouterBalancing.Core.Engine;

namespace RouterBalancing.Core.Update;

/// <summary>
/// Triển khai <see cref="IAppUpdateService"/> trên GitHub Releases của HKStudio011/router-balancing.
/// Chỉ hoạt động trên Windows (updater là process Windows); các method trả sentinel (null/false) thay vì ném lỗi.
/// </summary>
public sealed class GitHubAppUpdateService : IAppUpdateService
{
    private const string RepoOwner = "HKStudio011";
    private const string RepoName = "router-balancing";
    private const string UpdaterFileName = "RouterBalancing.Updater.exe";
    private const string UpdateFolderName = "RouterBalancing_Update";
    private static readonly Regex ReleaseTagPattern = new(@"^v\d+\.\d+\.\d+$", RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly TimeSpan _downloadIdleTimeout;
    private readonly TimeSpan _downloadRetryDelay;
    private readonly int _maxDownloadAttempts;
    private readonly SemaphoreSlim _downloadGate = new(1, 1);

    /// <summary>
    /// Public key (SPKI Base64) verify chữ ký zip update — production dùng
    /// <see cref="PackageSignatureVerifier.ReleasePublicKeyBase64"/>; test inject keypair khác.
    /// </summary>
    private readonly string _signingPublicKeyBase64;

    /// <inheritdoc />
    public string CurrentVersion { get; }

    /// <inheritdoc />
    public string? DownloadedZipPath { get; private set; }

    /// <inheritdoc />
    public string? LastDownloadError { get; private set; }

    /// <summary>
    /// Đường dẫn file chữ ký (.sig) đã tải kèm zip (nếu có).
    /// </summary>
    internal string? DownloadedSignaturePath { get; private set; }

    /// <summary>
    /// Tạo service với phiên bản lấy từ entry assembly của app.
    /// </summary>
    /// <param name="http">HttpClient dùng cho mọi request tới GitHub (GitHub yêu cầu header User-Agent).</param>
    public GitHubAppUpdateService(HttpClient http)
        : this(http, Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0")
    {
    }

    // Overload nội bộ cho test: Assembly.GetEntryAssembly() trong test host trả về testhost
    // chứ không phải app — không ép được thì mọi assertion về version sẽ phụ thuộc runner.
    internal GitHubAppUpdateService(HttpClient http, string currentVersion, string? signingPublicKeyBase64 = null,
        TimeSpan? downloadIdleTimeout = null, TimeSpan? downloadRetryDelay = null, int maxDownloadAttempts = 3)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(currentVersion);

        _http = http;
        CurrentVersion = currentVersion;
        _signingPublicKeyBase64 = signingPublicKeyBase64 ?? PackageSignatureVerifier.ReleasePublicKeyBase64;
        _downloadIdleTimeout = downloadIdleTimeout ?? TimeSpan.FromSeconds(60);
        _downloadRetryDelay = downloadRetryDelay ?? TimeSpan.FromMilliseconds(500);
        _maxDownloadAttempts = Math.Max(1, maxDownloadAttempts);
    }

    /// <inheritdoc />
    public async Task<ReleaseInfo?> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        // Update chỉ dành cho app Windows thật — trả null để caller báo "không kiểm tra được".
        if (!OperatingSystem.IsWindows()) return null;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest");
            request.Headers.UserAgent.ParseAdd($"RouterBalancing/{CurrentVersion}");

            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonSerializer.Deserialize<ReleaseInfo>(json);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Mất mạng/JSON hỏng → null để UpdateCoordinator bỏ qua lần kiểm tra này thay vì crash app.
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<ReleaseInfo?> CheckPreviousReleaseAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var previousTag = CurrentReleaseTag();
            if (previousTag is null) return null;
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/tags/{previousTag}");
            request.Headers.UserAgent.ParseAdd($"RouterBalancing/{CurrentVersion}");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            var previous = JsonSerializer.Deserialize<ReleaseInfo>(
                await response.Content.ReadAsStringAsync(cancellationToken));
            if (previous is null || previous.TagName != previousTag) return null;
            var assetName = $"router-balancing-{previous.TagName}-win.zip";
            var package = previous.Assets.SingleOrDefault(asset => asset.Name == assetName);
            var signature = previous.Assets.SingleOrDefault(asset => asset.Name == assetName + ".sig");
            if (package is null || signature is null) return null;
            return await AssetIsAvailableAsync(package, cancellationToken)
                && await AssetIsAvailableAsync(signature, cancellationToken)
                ? previous
                : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private string? CurrentReleaseTag()
    {
        var version = CurrentVersion.Trim().TrimStart('v');
        var parts = version.Split('.');
        if (parts.Length == 4 && parts[^1] == "0") version = string.Join('.', parts[..3]);
        var tag = "v" + version;
        return ReleaseTagPattern.IsMatch(tag) ? tag : null;
    }

    private async Task<bool> AssetIsAvailableAsync(ReleaseAsset asset, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, asset.BrowserDownloadUrl);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        return response.IsSuccessStatusCode;
    }

    /// <inheritdoc />
    public bool IsUpdateAvailable(ReleaseInfo release)
    {
        // So sánh thuần (không I/O) nên không cần Windows guard — UI hiển thị trạng thái update ở mọi nền tảng.
        try
        {
            var tag = release.TagName.TrimStart('v');
            return CompareVersions(tag, CurrentVersion) > 0;
        }
        catch (Exception)
        {
            // Release rỗng/khỏng hợp lệ → coi như không có bản mới, không để exception lọt ra caller.
            return false;
        }
    }

    /// <summary>
    /// So sánh hai version từng bậc, pad số 0 khi thiếu thành phần (v1.1 ≡ 1.1.0.0).
    /// Thành phần không parse được thành số coi như 0.
    /// </summary>
    private static int CompareVersions(string candidate, string current)
    {
        var candidateParts = candidate.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var currentParts = current.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var maxParts = Math.Max(candidateParts.Length, currentParts.Length);

        for (var i = 0; i < maxParts; i++)
        {
            var left = i < candidateParts.Length && int.TryParse(candidateParts[i], out var p1) ? p1 : 0;
            var right = i < currentParts.Length && int.TryParse(currentParts[i], out var p2) ? p2 : 0;
            if (left != right) return left.CompareTo(right);
        }

        return 0;
    }

    /// <inheritdoc />
    public async Task<string?> DownloadUpdateAsync(ReleaseInfo release, IProgress<int>? progress,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows()) return null;
        await _downloadGate.WaitAsync(cancellationToken);
        try
        {
            return await DownloadUpdateCoreAsync(release, progress, cancellationToken);
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    private async Task<string?> DownloadUpdateCoreAsync(ReleaseInfo release, IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        // Tải file + ghi đĩa là thao tác Windows-only theo contract của updater.
        if (!OperatingSystem.IsWindows()) return null;

        // Invalidate NGAY khi bắt đầu attempt mới: FileStream bên dưới dùng FileMode.Create nên sẽ
        // truncate zip cũ — nếu attempt này fail giữa chừng, path không được trỏ tới file rác
        // (InstallUpdateAsync chỉ check File.Exists nên sẽ cài bản hỏng).
        DownloadedZipPath = null;
        DownloadedSignaturePath = null;
        LastDownloadError = null;

        string? zipPath = null;
        string? signaturePath = null;
        try
        {
            var asset = release.Assets.FirstOrDefault(a =>
                a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                !a.Name.Contains("symbols", StringComparison.OrdinalIgnoreCase));

            if (asset is null)
            {
                LastDownloadError = "Release does not contain an update ZIP asset.";
                return null;
            }

            // Fail-closed: release không có file .sig → không tin được zip, từ chối update.
            // (Các release trước khi triển khai ký sẽ không cập nhật được — intended.)
            var signatureAsset = release.Assets.FirstOrDefault(a =>
                string.Equals(a.Name, asset.Name + ".sig", StringComparison.OrdinalIgnoreCase));
            if (signatureAsset is null)
            {
                DeletePartialFile(zipPath);
                LastDownloadError = "Release is missing the update package signature.";
                return null;
            }

            // Mỗi run có directory riêng: cleanup của run hỏng không được xóa package
            // đã tải thành công trước đó hoặc package mà run khác đang dùng.
            var tempDir = Path.Combine(Path.GetTempPath(), UpdateFolderName, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            zipPath = Path.Combine(tempDir, asset.Name);
            signaturePath = zipPath + ".sig";

            if (!await DownloadPackageAsync(asset, zipPath, progress, cancellationToken))
            {
                DeletePartialFile(zipPath);
                return null;
            }

            // Tải chữ ký (file nhỏ, đọc trọn 1 lần — không cần progress)
            var signatureRequest = new HttpRequestMessage(HttpMethod.Get, signatureAsset.BrowserDownloadUrl);
            signatureRequest.Headers.UserAgent.ParseAdd($"RouterBalancing/{CurrentVersion}");

            using var signatureResponse = await _http.SendAsync(signatureRequest, cancellationToken);
            if (!signatureResponse.IsSuccessStatusCode)
            {
                DeletePartialFile(zipPath);
                LastDownloadError = $"Update signature download returned HTTP {(int)signatureResponse.StatusCode}.";
                return null;
            }

            var signatureBytes = await signatureResponse.Content.ReadAsByteArrayAsync(cancellationToken);
            await File.WriteAllBytesAsync(signaturePath, signatureBytes, cancellationToken);

            DownloadedSignaturePath = signaturePath;
            DownloadedZipPath = zipPath;
            return zipPath;
        }
        catch (Exception ex)
        {
            // Giữ diagnostics không có credential/request body để coordinator báo đúng nguyên nhân.
            DeletePartialFile(zipPath);
            DeletePartialFile(signaturePath);
            LastDownloadError = ex is OperationCanceledException && cancellationToken.IsCancellationRequested
                ? "Update download was canceled."
                : ex.Message;
            return null;
        }
    }

    private async Task<bool> DownloadPackageAsync(ReleaseAsset asset, string zipPath, IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        string? validator = null;
        for (var attempt = 1; attempt <= _maxDownloadAttempts; attempt++)
        {
            var offset = validator is not null && File.Exists(zipPath) ? new FileInfo(zipPath).Length : 0;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, asset.BrowserDownloadUrl);
                request.Headers.UserAgent.ParseAdd($"RouterBalancing/{CurrentVersion}");
                if (offset > 0)
                {
                    request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(offset, null);
                    request.Headers.TryAddWithoutValidation("If-Range", validator);
                }

                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    LastDownloadError = $"Update download returned HTTP {(int)response.StatusCode}.";
                    if (!IsTransient(response.StatusCode) || attempt == _maxDownloadAttempts) return false;
                }
                else
                {
                    var contentRange = response.Content.Headers.ContentRange;
                    var validResume = offset > 0 && response.StatusCode == HttpStatusCode.PartialContent
                        && string.Equals(response.Headers.ETag?.ToString(), validator, StringComparison.Ordinal)
                        && contentRange?.From == offset && contentRange.To >= offset
                        && contentRange.Length > 0
                        && contentRange.To - offset + 1 == response.Content.Headers.ContentLength;
                    if (offset > 0 && response.StatusCode == HttpStatusCode.PartialContent && !validResume)
                    {
                        // Partial thuộc asset/validator khác không được ghép với response mới.
                        validator = null;
                        LastDownloadError = "Update asset changed during resume; restarting the download.";
                        if (attempt == _maxDownloadAttempts) return false;
                    }
                    else if (response.StatusCode is not HttpStatusCode.OK and not HttpStatusCode.PartialContent)
                    {
                        LastDownloadError = $"Update download returned unsupported HTTP {(int)response.StatusCode}.";
                        return false;
                    }
                    else if (offset == 0 && response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        LastDownloadError = "Update server returned partial content without a range request.";
                        return false;
                    }
                    else
                    {
                        var append = validResume;
                        if (!append) offset = 0;
                        validator = response.Headers.ETag?.ToString();
                        var expectedResponseBytes = response.Content.Headers.ContentLength ?? -1;
                        var totalBytes = append ? contentRange!.Length!.Value : expectedResponseBytes;
                        using var contentStream = new IdleWatchdogStream(
                            await response.Content.ReadAsStreamAsync(cancellationToken), _downloadIdleTimeout);
                        await using (var fileStream = new FileStream(zipPath, append ? FileMode.Append : FileMode.Create,
                            FileAccess.Write, FileShare.None))
                        {
                            var buffer = new byte[81920];
                            long readBytes = 0;
                            var lastReported = totalBytes > 0 ? (int)(offset * 100 / totalBytes) : 0;
                            int bytesRead;

                            while ((bytesRead = await contentStream.ReadAsync(buffer, cancellationToken)) > 0)
                            {
                                await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                                readBytes += bytesRead;

                                if (totalBytes > 0 && progress is not null)
                                {
                                    var pct = (int)((offset + readBytes) * 100 / totalBytes);
                                    if (pct > lastReported)
                                    {
                                        lastReported = pct;
                                        progress.Report(pct);
                                    }
                                }
                            }

                            if ((expectedResponseBytes > 0 && readBytes != expectedResponseBytes)
                                || (totalBytes > 0 && offset + readBytes != totalBytes))
                            {
                                throw new EndOfStreamException(
                                    $"Incomplete update download: expected {totalBytes} bytes, received {offset + readBytes}.");
                            }
                        }

                        LastDownloadError = null;
                        return true;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
            {
                LastDownloadError = ex.Message;
                if (attempt == _maxDownloadAttempts) return false;
            }

            if (attempt < _maxDownloadAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(
                    _downloadRetryDelay.TotalMilliseconds * Math.Pow(2, attempt - 1)), cancellationToken);
            }
        }

        return false;
    }

    private static bool IsTransient(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || (int)statusCode >= 500;

    // File.Delete không ném khi file không tồn tại; có thể fail nếu file bị khóa — khi đó giữ nguyên,
    // vô hại vì DownloadedZipPath đã null nên updater không thể dùng nhầm file rác.
    private static void DeletePartialFile(string? zipPath)
    {
        if (zipPath is null) return;

        try
        {
            File.Delete(zipPath);
        }
        catch (Exception)
        {
            // Không xóa được file rác trong temp (đĩa đầy/file khóa) — đã xử lý bằng cách không trỏ path tới nó.
        }
    }

    /// <inheritdoc />
    public Task<bool> InstallUpdateAsync()
    {
        // Updater là process Windows — ngoài Windows luôn trả false.
        if (!OperatingSystem.IsWindows()) return Task.FromResult(false);

        if (DownloadedZipPath is null || !File.Exists(DownloadedZipPath)) return Task.FromResult(false);

        // Verify chữ ký TRƯỚC khi khởi động updater (threat model: zip bị tamper trên đĩa
        // sau khi tải hoặc release bị giả mạo) — fail-closed: không xác thực được thì xóa zip.
        if (DownloadedSignaturePath is null ||
            !PackageSignatureVerifier.Verify(DownloadedZipPath, DownloadedSignaturePath, _signingPublicKeyBase64))
        {
            DeletePartialFile(DownloadedZipPath);
            DeletePartialFile(DownloadedSignaturePath);
            DownloadedZipPath = null;
            DownloadedSignaturePath = null;
            return Task.FromResult(false);
        }

        try
        {
            var appDir = AppContext.BaseDirectory;
            if (FindUpdaterPath(appDir) is null) return Task.FromResult(false);

            // Updater phải chạy từ shadow copy ngoài appDir: chạy từ chính appDir thì
            // process giữ khóa RouterBalancing.Updater.dll → zip extract (overwrite)
            // không ghi đè được chính dll đó → "file is being used by another process".
            var shadowDir = PrepareUpdaterShadowCopy(appDir);
            if (shadowDir is null) return Task.FromResult(false);

            var psi = BuildUpdaterStartInfo(DownloadedZipPath, Environment.ProcessId, appDir);
            psi.FileName = Path.Combine(shadowDir, UpdaterFileName);

            Process.Start(psi);
            return Task.FromResult(true);
        }
        catch (Exception)
        {
            // Không khởi động được updater (file hỏng, thiếu quyền...) → false để UI báo lỗi cài đặt.
            return Task.FromResult(false);
        }
    }

    /// <summary>
    /// Copy file runtime của updater sang <c>%TEMP%\RouterBalancing_Updater</c> để process
    /// mới không giữ khóa file trong appDir. Updater là self-contained (SelfContained flow
    /// từ publish của app chính) nên phải copy kèm runtime files + host binaries — chỉ copy
    /// 4 file app thì host chết với "hostpolicy.dll not found" trước khi managed code chạy
    /// (xem <see cref="CopySelfContainedRuntime"/> cho cách liệt kê từ deps.json).
    /// </summary>
    /// <returns>Thư mục chứa bản copy; null khi copy thất bại (đĩa đầy/thiếu quyền).</returns>
    internal static string? PrepareUpdaterShadowCopy(string appDir)
    {
        try
        {
            var shadowDir = Path.Combine(
                Path.GetTempPath(), "RouterBalancing_Updater", $"v{Environment.ProcessId}-{Environment.TickCount64}");
            Directory.CreateDirectory(shadowDir);

            foreach (var file in Directory.EnumerateFiles(appDir, "RouterBalancing.Updater.*"))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
                    continue;
                File.Copy(file, Path.Combine(shadowDir, name), overwrite: true);
            }

            // Không có exe trong bản copy → updater không chạy được, coi như prepare fail
            if (!File.Exists(Path.Combine(shadowDir, UpdaterFileName)))
                return null;

            CopySelfContainedRuntime(appDir, shadowDir);
            return shadowDir;
        }
        catch (Exception)
        {
            // Copy fail → caller trả false; thư mục dở dang best-effort để System temp dọn.
            return null;
        }
    }

    /// <summary>
    /// Copy runtime files mà updater self-contained cần cạnh exe: host binaries implicit
    /// (hostfxr/hostpolicy không nằm trong deps.json) + mọi managed/native file liệt kê
    /// trong targets của deps.json. File thiếu trong appDir được bỏ qua (best-effort) —
    /// updater đã chạy từ appDir trước đó nên nếu file thật sự cần mà thiếu thì update
    /// đã hỏng từ lúc cài.
    /// </summary>
    private static void CopySelfContainedRuntime(string appDir, string shadowDir)
    {
        foreach (var host in new[] { "hostfxr.dll", "hostpolicy.dll" })
        {
            CopyIfExists(appDir, shadowDir, host);
        }

        var depsPath = Path.Combine(appDir, Path.GetFileNameWithoutExtension(UpdaterFileName) + ".deps.json");
        if (!File.Exists(depsPath)) return;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(depsPath));
            foreach (var target in doc.RootElement.GetProperty("targets").EnumerateObject())
            {
                foreach (var package in target.Value.EnumerateObject())
                {
                    // Key của runtime/native chính là tên file flattened trong appDir publish
                    if (package.Value.TryGetProperty("runtime", out var runtime))
                    {
                        foreach (var file in runtime.EnumerateObject())
                        {
                            CopyIfExists(appDir, shadowDir, file.Name);
                        }
                    }

                    if (package.Value.TryGetProperty("native", out var native))
                    {
                        foreach (var file in native.EnumerateObject())
                        {
                            CopyIfExists(appDir, shadowDir, file.Name);
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
            // deps.json hỏng/không đọc được — giữ4 file app; updater sẽ fail rõ ràng
            // (Event 1023) thay vì nuốt lỗi im lặng.
        }
    }

    private static void CopyIfExists(string appDir, string shadowDir, string fileName)
    {
        var src = Path.Combine(appDir, fileName);
        if (File.Exists(src))
        {
            File.Copy(src, Path.Combine(shadowDir, fileName), overwrite: true);
        }
    }

    /// <summary>
    /// Xây <see cref="ProcessStartInfo"/> khởi chạy updater với đúng sequence
    /// <c>--zip &lt;zip&gt; --pid &lt;pid&gt; --app-dir &lt;dir&gt;</c> mà parser của updater yêu cầu.
    /// </summary>
    /// <param name="zipPath">Đường dẫn zip update đã tải.</param>
    /// <param name="parentPid">PID của app để updater chờ process thoát trước khi ghi đè.</param>
    /// <param name="appDir">Thư mục cài đặt của app (thường là <c>AppContext.BaseDirectory</c>).</param>
    internal static ProcessStartInfo BuildUpdaterStartInfo(string zipPath, int parentPid, string appDir)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Normal,
        };

        // Dùng ArgumentList thay vì nối chuỗi `Arguments` thủ công: appDir luôn kết thúc bằng '\',
        // nên `--app-dir "C:\...\net10.0\"` bị Windows parse theo odd-backslash rule — '\' cuối
        // escape dấu quote đóng, updater nhận arg thừa ký tự '"' → backup bị skip và extract
        // tạo thư mục lỗi. ArgumentList để .NET tự quote từng phần tử đúng chuẩn CommandLineToArgvW.
        psi.ArgumentList.Add("--zip");
        psi.ArgumentList.Add(zipPath);

        // --pid để updater chờ app chết hẳn trước khi ghi đè file đang chạy.
        psi.ArgumentList.Add("--pid");
        psi.ArgumentList.Add(parentPid.ToString());

        psi.ArgumentList.Add("--app-dir");
        psi.ArgumentList.Add(appDir);

        return psi;
    }

    private static string? FindUpdaterPath(string appDir)
    {
        var candidates = new[]
        {
            Path.Combine(appDir, UpdaterFileName),
        };

        return candidates.FirstOrDefault(File.Exists);
    }
}
