using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using RouterBalancing.Core.Update;

if (args.Contains("--print-core-version"))
{
    using var http = new HttpClient();
    var service = new GitHubAppUpdateService(http);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        coreVersion = typeof(GitHubAppUpdateService).Assembly.GetName().Version?.ToString(),
        coreSha256 = Convert.ToHexString(SHA256.HashData(
            File.ReadAllBytes(typeof(GitHubAppUpdateService).Assembly.Location))).ToLowerInvariant(),
        currentVersion = service.CurrentVersion,
    }));
    return 0;
}

if (args.Length is < 1 or > 2 || (args.Length == 2 && args[1] != "--install")
    || !Regex.IsMatch(args[0], @"^v\d+\.\d+\.\d+$"))
{
    Console.Error.WriteLine("Usage: LegacyUpdateDownloadDriver <release-tag> [--install] | --print-core-version");
    return 2;
}

var releaseTag = args[0];
var assetName = $"router-balancing-{releaseTag}-win.zip";
var baseUrl = $"https://github.com/HKStudio011/router-balancing/releases/download/{releaseTag}/{assetName}";
var release = new ReleaseInfo(releaseTag, $"https://github.com/HKStudio011/router-balancing/releases/tag/{releaseTag}",
    null,
    [
        new ReleaseAsset(assetName, baseUrl),
        new ReleaseAsset(assetName + ".sig", baseUrl + ".sig"),
    ]);
using var client = new HttpClient();
var updater = new GitHubAppUpdateService(client);
var progress = new Progress<int>(percent =>
{
    if (percent % 10 == 0) Console.Error.WriteLine($"Download={percent}%");
});
var zipPath = await updater.DownloadUpdateAsync(release, progress);
if (zipPath is null)
{
    Console.Error.WriteLine("Released downloader returned no package.");
    return 3;
}

bool? installStarted = null;
if (args.Contains("--install"))
{
    installStarted = await updater.InstallUpdateAsync();
    if (installStarted != true)
    {
        Console.Error.WriteLine("Released InstallUpdateAsync failed to start the updater.");
        return 4;
    }
}

Console.WriteLine(JsonSerializer.Serialize(new
{
    zipPath,
    signaturePath = zipPath + ".sig",
    coreVersion = typeof(GitHubAppUpdateService).Assembly.GetName().Version?.ToString(),
    coreSha256 = Convert.ToHexString(SHA256.HashData(
        File.ReadAllBytes(typeof(GitHubAppUpdateService).Assembly.Location))).ToLowerInvariant(),
    currentVersion = updater.CurrentVersion,
    assetName,
    length = new FileInfo(zipPath).Length,
    sha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(zipPath))).ToLowerInvariant(),
    installStarted,
}));
return 0;
