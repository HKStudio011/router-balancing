using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.Core.Update;

namespace router_balancing_test.Update;

public sealed class PreviousReleaseRecoveryTests
{
    [Fact]
    public async Task RestoreAsync_DownloadsAndVerifiesOnlyFailedComponent()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-recovery-");
        await using var server = new PreviousReleaseServer();
        try
        {
            var previous = install.FullName;
            var owner = Path.Combine(previous, "Owner", "RouterBalancing.SocketOwner.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(owner)!);
            File.WriteAllText(owner, "owner-current");
            var failedFile = Path.Combine(previous, "App", "new-only.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(failedFile)!);
            File.WriteAllText(failedFile, "new-only");
            var failedManifest = new ComponentUpdateManifest
            {
                ReleaseId = "failed",
                ProtocolMajor = 1,
                Components =
                {
                    new ComponentPayload(ComponentKind.App, true, "failed",
                        [new ComponentFile("App/new-only.dll", new string('a', 64))]),
                },
            };
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, previous, failedManifest);

            Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
            Assert.Equal("previous-app", File.ReadAllText(Path.Combine(previous, "App", "router-balancing.exe")));
            Assert.Equal("owner-current", File.ReadAllText(owner));
            Assert.False(File.Exists(failedFile));
            Assert.Equal("/v1.12.4/router-balancing-v1.12.4-win.zip", server.ZipPath);
            Assert.Equal("/v1.12.4/router-balancing-v1.12.4-win.zip.sig", server.SignaturePath);
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_RestoresPreviousManifestsWhenPresent()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-manifest-");
        await using var server = new PreviousReleaseServer(includeManifest: true);
        try
        {
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));
            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, install.FullName,
                new ComponentUpdateManifest { ReleaseId = "failed", ProtocolMajor = 1 });

            Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
            Assert.Equal("1.12.4", JsonDocument.Parse(File.ReadAllText(
                Path.Combine(install.FullName, "bundle.json"))).RootElement.GetProperty("releaseId").GetString());
            Assert.Equal("1.12.4", JsonDocument.Parse(File.ReadAllText(
                Path.Combine(install.FullName, "component-manifest.json"))).RootElement.GetProperty("releaseId").GetString());
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_MissingPreviousManifest_DeletesFailedManifest()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-missing-manifest-");
        await using var server = new PreviousReleaseServer();
        try
        {
            File.WriteAllText(Path.Combine(install.FullName, "component-manifest.json"), "failed");
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, install.FullName,
                new ComponentUpdateManifest { ReleaseId = "failed", ProtocolMajor = 1 });

            Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
            Assert.False(File.Exists(Path.Combine(install.FullName, "component-manifest.json")));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_MismatchedPreviousRelease_ReturnsRecoveryRequired()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-wrong-release-");
        await using var server = new PreviousReleaseServer(includeManifest: true, manifestReleaseId: "1.12.3");
        try
        {
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, install.FullName,
                new ComponentUpdateManifest { ReleaseId = "failed", ProtocolMajor = 1 });

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_ManifestPathOutsideComponent_DoesNotDeleteOtherComponents()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-prefix-guard-");
        await using var server = new PreviousReleaseServer();
        try
        {
            var owner = Path.Combine(install.FullName, "Owner", "owner.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(owner)!);
            File.WriteAllText(owner, "owner-current");
            var failedManifest = new ComponentUpdateManifest
            {
                ReleaseId = "failed",
                ProtocolMajor = 1,
                Components =
                {
                    new ComponentPayload(ComponentKind.App, true, "failed",
                        [new ComponentFile("Owner/owner.dll", new string('a', 64))]),
                },
            };
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, install.FullName, failedManifest);

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.Equal("owner-current", File.ReadAllText(owner));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_MalformedLaterPath_DoesNotDeleteEarlierValidFiles()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-atomic-paths-");
        await using var server = new PreviousReleaseServer();
        try
        {
            var valid = Path.Combine(install.FullName, "App", "valid.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(valid)!);
            File.WriteAllText(valid, "keep");
            var failedManifest = new ComponentUpdateManifest
            {
                ReleaseId = "failed",
                ProtocolMajor = 1,
                Components =
                {
                    new ComponentPayload(ComponentKind.App, true, "failed",
                    [
                        new ComponentFile("App/valid.dll", new string('a', 64)),
                        new ComponentFile("App/../escape.dll", new string('b', 64)),
                    ]),
                },
            };
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, install.FullName, failedManifest);

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.Equal("keep", File.ReadAllText(valid));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_PackageContainsDirectoryEntries_RollsBack()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-directories-");
        await using var server = new PreviousReleaseServer(includeDirectoryEntries: true);
        try
        {
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, install.FullName,
                new ComponentUpdateManifest { ReleaseId = "failed", ProtocolMajor = 1 });

            Assert.Equal(ComponentUpdateOutcome.RolledBack, outcome);
            Assert.Equal("previous-app", File.ReadAllText(
                Path.Combine(install.FullName, "App", "router-balancing.exe")));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_MissingPreviousRelease_ReturnsRecoveryRequiredWithoutDeleting()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-missing-");
        await using var server = new PreviousReleaseServer(returnsNotFound: true);
        try
        {
            var current = Path.Combine(install.FullName, "App", "current.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(current)!);
            File.WriteAllText(current, "current");
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v0.0.0", ComponentKind.App, install.FullName,
                new ComponentUpdateManifest { ReleaseId = "current", ProtocolMajor = 1 });

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.Equal("current", File.ReadAllText(current));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAsync_InvalidSignature_ReturnsRecoveryRequiredWithoutDeleting()
    {
        var install = Directory.CreateTempSubdirectory("rb-previous-signature-");
        await using var server = new PreviousReleaseServer(invalidSignature: true);
        try
        {
            var current = Path.Combine(install.FullName, "App", "current.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(current)!);
            File.WriteAllText(current, "current");
            var recovery = new PreviousReleaseRecovery(new HttpClient { BaseAddress = server.BaseAddress },
                server.PublicKeyBase64, () => Task.FromResult(true));

            var outcome = await recovery.RestoreAsync("v1.12.4", ComponentKind.App, install.FullName,
                new ComponentUpdateManifest { ReleaseId = "current", ProtocolMajor = 1 });

            Assert.Equal(ComponentUpdateOutcome.RecoveryRequired, outcome);
            Assert.Equal("current", File.ReadAllText(current));
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

    private sealed class PreviousReleaseServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly bool _returnsNotFound;
        private readonly bool _invalidSignature;
        private readonly bool _includeDirectoryEntries;
        private readonly bool _includeManifest;
        private readonly string _manifestReleaseId;
        private readonly TestSigningKey _key = new();
        private readonly byte[] _package;

        public PreviousReleaseServer(bool returnsNotFound = false, bool invalidSignature = false,
            bool includeDirectoryEntries = false, bool includeManifest = false,
            string manifestReleaseId = "1.12.4")
        {
            _returnsNotFound = returnsNotFound;
            _invalidSignature = invalidSignature;
            _includeDirectoryEntries = includeDirectoryEntries;
            _includeManifest = includeManifest;
            _manifestReleaseId = manifestReleaseId;
            BaseAddress = new Uri($"http://127.0.0.1:{FreePort()}/");
            PublicKeyBase64 = _key.PublicKeyBase64;
            _package = CreatePackage(_includeDirectoryEntries, _includeManifest, _manifestReleaseId);
            _listener.Prefixes.Add(BaseAddress.ToString());
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        public Uri BaseAddress { get; }
        public string PublicKeyBase64 { get; }
        public string ZipPath { get; private set; } = string.Empty;
        public string SignaturePath { get; private set; } = string.Empty;

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (HttpListenerException) { break; }
                var path = context.Request.Url?.AbsolutePath ?? string.Empty;
                if (path.EndsWith(".sig", StringComparison.Ordinal)) SignaturePath = path;
                else ZipPath = path;
                if (_returnsNotFound)
                {
                    context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                    context.Response.Close();
                    continue;
                }
                var payload = path.EndsWith(".sig", StringComparison.Ordinal)
                    ? Encoding.UTF8.GetBytes(_invalidSignature ? "invalid" : _key.SignToBase64(_package))
                    : _package;
                await context.Response.OutputStream.WriteAsync(payload);
                context.Response.Close();
            }
        }

        private static byte[] CreatePackage(bool includeDirectoryEntries, bool includeManifest, string releaseId)
        {
            using var content = new MemoryStream();
            using (var archive = new ZipArchive(content, ZipArchiveMode.Create, true))
            {
                if (includeDirectoryEntries)
                {
                    archive.CreateEntry("App/");
                    archive.CreateEntry("App/nested/");
                }
                var entry = archive.CreateEntry("App/router-balancing.exe");
                using (var writer = new StreamWriter(entry.Open())) writer.Write("previous-app");
                if (includeManifest)
                {
                    using (var writer = new StreamWriter(archive.CreateEntry("bundle.json").Open()))
                        writer.Write($"{{\"releaseId\":\"{releaseId}\"}}");
                    using (var writer = new StreamWriter(archive.CreateEntry("component-manifest.json").Open()))
                        writer.Write($"{{\"releaseId\":\"{releaseId}\"}}");
                }
            }
            return content.ToArray();
        }

        public ValueTask DisposeAsync()
        {
            _listener.Stop();
            _listener.Close();
            _key.Dispose();
            return ValueTask.CompletedTask;
        }

        private static int FreePort()
        {
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }
}
