using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Security;
using RouterBalancing.Core.Server;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Storage;
using RouterBalancing.Core.Update;
using static router_balancing_test.Update.LegacyReleasedUpdateAcceptanceTests;

namespace router_balancing_test.Update;

/// <summary>Acceptance request thật qua Owner/Keeper executables, chạy riêng bằng <c>--explicit on</c>.</summary>
public sealed class GenerationalRequestAcceptanceTests
{
    private const string ResponseMarker = "GENERATIONAL_REQUEST_OK";

    [Fact]
    public async Task FakeProvider_CountsUnexpectedRoutesInTotalRequestCount()
    {
        await using var provider = await StartFakeProviderAsync();
        using var client = new HttpClient { BaseAddress = new Uri(provider.Urls.Single()) };
        using var wrongPath = await client.GetAsync("/not-the-chat-endpoint");
        Assert.Equal(HttpStatusCode.NotFound, wrongPath.StatusCode);
        using var chat = await client.PostAsync("/v1/chat/completions", new StringContent("{}", Encoding.UTF8,
            "application/json"));
        Assert.Equal(HttpStatusCode.OK, chat.StatusCode);

        var observation = FakeProviderObservation.Snapshot();
        Assert.Equal(2, observation.RequestCount);
    }

    [Fact(Explicit = true)]
    public async Task V113_FakeClientToFakeProvider_CompletesHttpRoundTrip()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Generational request acceptance requires Windows named pipes.");

        var generation = Environment.GetEnvironmentVariable("ROUTER_BALANCING_ACCEPTANCE_GENERATION")
            ?? throw new InvalidOperationException("A published 1.13 generation is required.");
        generation = Path.GetFullPath(generation);
        var expectedAppVersion = Environment.GetEnvironmentVariable("ROUTER_BALANCING_ACCEPTANCE_APP_VERSION");
        var appVersion = FileVersionInfo.GetVersionInfo(
            Path.Combine(generation, "App", "router-balancing.exe")).FileVersion;
        if (!string.IsNullOrEmpty(expectedAppVersion)) Assert.Equal(expectedAppVersion, appVersion);

        var root = Directory.CreateTempSubdirectory("rb-generational-request-");
        var data = Path.Combine(root.FullName, "data");
        var evidence = Path.Combine(
            Environment.GetEnvironmentVariable("ROUTER_BALANCING_ACCEPTANCE_EVIDENCE")
                ?? Path.Combine(root.FullName, "evidence"),
            "request-response");
        Directory.CreateDirectory(evidence);
        Process? ownerProcess = null;
        WebApplication? provider = null;
        Task<string>? ownerStdout = null;
        Task<string>? ownerStderr = null;
        try
        {
            var releaseId = Path.GetFileName(generation);
            var zip = Path.Combine(root.FullName, "generation.zip");
            ZipFile.CreateFromDirectory(generation, zip);
            using var key = new TestSigningKey();
            var signature = zip + ".sig";
            File.WriteAllText(signature, key.SignToBase64(File.ReadAllBytes(zip)));

            provider = await StartFakeProviderAsync();
            var providerUri = new Uri(provider.Urls.Single());
            var providerBaseUrl = $"{providerUri.Scheme}://{providerUri.Host}:{providerUri.Port}";
            var port = FreePort();
            var ownerExe = Path.Combine(generation, "Owner", "RouterBalancing.SocketOwner.exe");
            var start = new ProcessStartInfo
            {
                FileName = ownerExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(ownerExe)!,
                Environment =
                {
                    ["ROUTER_BALANCING_DATA_DIRECTORY"] = data,
                    ["ROUTER_BALANCING_RELEASE_PUBLIC_KEY"] = key.PublicKeyBase64,
                },
            };
            foreach (var argument in new[]
            {
                "--generation-dir", generation,
                "--package", zip,
                "--signature", signature,
                "--public-key", key.PublicKeyBase64,
                "--port", port.ToString(),
            })
            {
                start.ArgumentList.Add(argument);
            }
            ownerProcess = Process.Start(start)
                ?? throw new InvalidOperationException("Cannot start the 1.13 Socket Owner.");
            ownerStdout = ownerProcess.StandardOutput.ReadToEndAsync();
            ownerStderr = ownerProcess.StandardError.ReadToEndAsync();
            await WaitForHealthAsync(ownerProcess, port);

            var request = await AssertRequestRoundTripAsync(data, port, providerBaseUrl);
            Assert.False(ownerProcess.HasExited);

            WriteSummary(evidence, new Dictionary<string, object?>
            {
                ["state"] = "Passed",
                ["commit"] = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                ["releaseId"] = releaseId,
                ["appFileVersion"] = appVersion,
                ["ownerProcessId"] = ownerProcess.Id,
                ["ownerRunning"] = !ownerProcess.HasExited,
                ["clientStatusCode"] = request.ClientStatusCode,
                ["responseMarker"] = ResponseMarker,
                ["clientRequestedStream"] = false,
                ["upstreamForcedStream"] = request.UpstreamForcedStream,
                ["upstreamRequestCount"] = request.UpstreamRequestCount,
                ["upstreamMethod"] = request.UpstreamMethod,
                ["upstreamPath"] = request.UpstreamPath,
                ["upstreamProviderAuthenticated"] = request.UpstreamProviderAuthenticated,
                ["upstreamModel"] = request.UpstreamModel,
            });
        }
        catch (Exception ex)
        {
            WriteSummary(evidence, new Dictionary<string, object?>
            {
                ["state"] = "Failed",
                ["commit"] = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                ["appFileVersion"] = appVersion,
                ["ownerProcessId"] = ownerProcess?.Id,
                ["error"] = ex.ToString(),
            });
            throw;
        }
        finally
        {
            if (ownerProcess is { HasExited: false })
            {
                ownerProcess.Kill(entireProcessTree: true);
                await ownerProcess.WaitForExitAsync();
            }
            if (ownerProcess is not null)
            {
                await WriteProcessOutputAsync(evidence, ownerStdout, ownerStderr);
                ownerProcess.Dispose();
            }
            CopyTrace(data, evidence, "owner-startup-trace.log");
            CopyTrace(data, evidence, "keeper-startup-trace.log");
            if (provider is not null) await provider.DisposeAsync();
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Fact(Explicit = true)]
    public async Task V113_SimulatedUpdateThenFakeClient_CompletesHttpRoundTrip()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Simulated update acceptance requires Windows named pipes.");

        var package = Path.GetFullPath(Environment.GetEnvironmentVariable("ROUTER_BALANCING_ACCEPTANCE_UPDATE_PACKAGE")
            ?? throw new InvalidOperationException("A test-signed 1.13.5 update package is required."));
        var publicKey = Environment.GetEnvironmentVariable("ROUTER_BALANCING_ACCEPTANCE_UPDATE_PUBLIC_KEY")
            ?? throw new InvalidOperationException("The ephemeral update public key is required.");
        var expectedAppVersion = Environment.GetEnvironmentVariable("ROUTER_BALANCING_ACCEPTANCE_APP_VERSION");
        using var fixture = new LegacyReleasedFixture(
            deleteOnDispose: Environment.GetEnvironmentVariable("RB_KEEP_EVIDENCE") != "1");
        var evidence = Path.Combine(
            Environment.GetEnvironmentVariable("ROUTER_BALANCING_ACCEPTANCE_EVIDENCE")
                ?? Path.Combine(fixture.Root, "evidence"),
            "simulated-update-request");
        Directory.CreateDirectory(evidence);
        WebApplication? provider = null;
        string? migrationState = null;
        string? appVersion = null;
        int? appProcessId = null;
        try
        {
            Assert.True(PackageSignatureVerifier.Verify(package, package + ".sig", publicKey),
                "The simulated update package signature is invalid.");
            var packageLength = new FileInfo(package).Length;
            var packageSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(package))).ToLowerInvariant();
            var port = FreePort();
            var legacy = await LegacyReleasedFixture.EnsureReleasedV1124Async();
            Directory.CreateDirectory(Path.Combine(fixture.InstallRoot, "operator-backup"));
            File.WriteAllText(Path.Combine(fixture.InstallRoot, "operator-backup", "config.json"), "keep");
            var staleWebView = Path.Combine(fixture.InstallRoot, "App", "router-balancing.exe.WebView2",
                "EBWebView", "BrowserMetrics", "BrowserMetrics-test.pma");
            Directory.CreateDirectory(Path.GetDirectoryName(staleWebView)!);
            File.WriteAllText(staleWebView, "stale-cache");
            var staleLegacyWebView = Path.Combine(fixture.InstallRoot, "router-balancing.exe.WebView2",
                "EBWebView", "BrowserMetrics", "BrowserMetrics-legacy.pma");
            Directory.CreateDirectory(Path.GetDirectoryName(staleLegacyWebView)!);
            File.WriteAllText(staleLegacyWebView, "stale-legacy-cache");
            var updaterExit = await RunLegacyUpdaterAsync(fixture, publicKey, legacy, package, port);
            Assert.Equal(0, updaterExit);
            var committed = await WaitOutcomeAsync(fixture.StateDirectory);
            migrationState = committed.State;
            appProcessId = committed.AppProcessId;
            Assert.Equal("Committed", committed.State);
            Assert.Equal("1.13.5", committed.ReleaseId);
            Assert.True(committed.AppProcessId > 0);
            Assert.True(File.Exists(Path.Combine(fixture.InstallRoot, "operator-backup", "config.json")));
            Assert.False(Directory.Exists(Path.GetDirectoryName(staleWebView)));
            Assert.False(Directory.Exists(Path.GetDirectoryName(staleLegacyWebView)));
            using var stableBundle = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(fixture.InstallRoot, "bundle.json")));
            Assert.DoesNotContain(stableBundle.RootElement.GetProperty("files").EnumerateArray(),
                file => file.GetProperty("path").GetString()!.Contains("router-balancing.exe.WebView2/",
                    StringComparison.OrdinalIgnoreCase));
            TrackRootProcesses(fixture);
            var ownerPort = ReadConfiguredPort(fixture.StateDirectory);
            await LegacyReleasedUpdateAcceptanceTests.WaitForHealthAsync(ownerPort);

            var generation = committed.GenerationDirectory
                ?? throw new InvalidOperationException("Committed generation path is missing.");
            var appExe = Path.Combine(generation, "App", "router-balancing.exe");
            appVersion = FileVersionInfo.GetVersionInfo(appExe).FileVersion;
            if (!string.IsNullOrEmpty(expectedAppVersion)) Assert.Equal(expectedAppVersion, appVersion);
            using var app = Process.GetProcessById(committed.AppProcessId!.Value);
            var runningAppPath = app.MainModule?.FileName;
            Assert.NotNull(runningAppPath);
            // Process object giữ handle của App vừa launch; image path khóa PID với generation đã verify.
            Assert.Equal(Path.GetFullPath(appExe), Path.GetFullPath(runningAppPath), StringComparer.OrdinalIgnoreCase);
            Assert.False(app.HasExited);
            var ownerDirectory = Path.Combine(generation, "Owner");
            Assert.Equal(1, CountProcessesUnder(ownerDirectory));

            provider = await StartFakeProviderAsync();
            var providerUri = new Uri(provider.Urls.Single());
            var providerBaseUrl = $"{providerUri.Scheme}://{providerUri.Host}:{providerUri.Port}";
            var request = await AssertRequestRoundTripAsync(fixture.StateDirectory, ownerPort, providerBaseUrl);
            Assert.False(app.HasExited);
            Assert.Equal(1, CountProcessesUnder(ownerDirectory));

            WriteSummary(evidence, new Dictionary<string, object?>
            {
                ["state"] = "Passed",
                ["commit"] = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                ["migrationState"] = committed.State,
                ["releaseId"] = committed.ReleaseId,
                ["appFileVersion"] = appVersion,
                ["appProcessId"] = appProcessId,
                ["appRunning"] = !app.HasExited,
                ["appImagePathVerified"] = true,
                ["ownerProcessCount"] = CountProcessesUnder(ownerDirectory),
                ["clientStatusCode"] = request.ClientStatusCode,
                ["responseMarker"] = ResponseMarker,
                ["clientRequestedStream"] = false,
                ["upstreamForcedStream"] = request.UpstreamForcedStream,
                ["upstreamRequestCount"] = request.UpstreamRequestCount,
                ["upstreamMethod"] = request.UpstreamMethod,
                ["upstreamPath"] = request.UpstreamPath,
                ["upstreamProviderAuthenticated"] = request.UpstreamProviderAuthenticated,
                ["upstreamModel"] = request.UpstreamModel,
                ["packageLength"] = packageLength,
                ["packageSha256"] = packageSha256,
            });
        }
        catch (Exception ex)
        {
            WriteSummary(evidence, new Dictionary<string, object?>
            {
                ["state"] = "Failed",
                ["commit"] = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                ["migrationState"] = migrationState,
                ["appFileVersion"] = appVersion,
                ["appProcessId"] = appProcessId,
                ["error"] = ex.ToString(),
            });
            throw;
        }
        finally
        {
            TrackRootProcesses(fixture);
            CopyTrace(fixture.StateDirectory, evidence, "owner-startup-trace.log");
            CopyTrace(fixture.StateDirectory, evidence, "keeper-startup-trace.log");
            CopyTrace(fixture.StateDirectory, evidence, "legacy-bootstrap-result.json");
            if (provider is not null) await provider.DisposeAsync();
            SqliteConnection.ClearAllPools();
        }
    }

    private static async Task<RequestEvidence> AssertRequestRoundTripAsync(
        string data, int port, string providerBaseUrl)
    {
        var options = new DbContextOptionsBuilder<RouterBalancingDbContext>()
            .UseSqlite($"Data Source={Path.Combine(data, "router-balancing.db")}")
            .Options;
        var dbFactory = new AcceptanceDbContextFactory(options);
        var protector = new DpapiSecretProtector();
        await using (var db = dbFactory.CreateDbContext())
        {
            db.Providers.Add(new Provider
            {
                Name = "acceptance-fake-provider",
                Identifier = "acceptance-fake",
                BaseUrl = providerBaseUrl,
                Type = ProviderType.OpenAI,
                Enabled = true,
                Models = { new Model { ModelId = "fake-model", Enabled = true } },
                Accounts =
                {
                    new ProviderAccount
                    {
                        Name = "fake-account",
                        Enabled = true,
                        ApiKeyEncrypted = protector.Protect("sk-fake-provider"),
                    },
                },
            });
            await db.SaveChangesAsync();
        }
        var clientKeys = new ClientKeyService(dbFactory);
        var (_, clientKey) = await clientKeys.CreateAsync(new ClientKeyDraft("acceptance-client", null, null));

        using var client = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(30),
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", clientKey);
        const string requestJson = """
            {"model":"fake-model","messages":[{"role":"user","content":"Return the acceptance marker."}],"stream":false}
            """;
        using var response = await client.PostAsync("/v1/chat/completions",
            new StringContent(requestJson, Encoding.UTF8, "application/json"));
        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"Expected HTTP 200, got {(int)response.StatusCode}: {responseBody}");
        using var responseJson = JsonDocument.Parse(responseBody);
        Assert.Equal(ResponseMarker, responseJson.RootElement.GetProperty("choices")[0]
            .GetProperty("message").GetProperty("content").GetString());

        var observation = FakeProviderObservation.Snapshot();
        Assert.Equal(1, observation.RequestCount);
        Assert.Equal("POST", observation.Method);
        Assert.Equal("/v1/chat/completions", observation.Path);
        Assert.Equal("Bearer sk-fake-provider", observation.Authorization);
        using var upstreamJson = JsonDocument.Parse(observation.Body
            ?? throw new InvalidOperationException("Fake provider did not capture a request body."));
        Assert.Equal("fake-model", upstreamJson.RootElement.GetProperty("model").GetString());
        Assert.Equal("Return the acceptance marker.", upstreamJson.RootElement
            .GetProperty("messages")[0].GetProperty("content").GetString());
        // Client non-stream được giữ JSON; Keeper cố ý stream upstream để tránh idle rồi aggregate.
        var upstreamForcedStream = upstreamJson.RootElement.GetProperty("stream").GetBoolean();
        Assert.True(upstreamForcedStream);
        return new RequestEvidence((int)response.StatusCode, upstreamForcedStream, observation.RequestCount,
            observation.Method, observation.Path, observation.Authorization == "Bearer sk-fake-provider",
            upstreamJson.RootElement.GetProperty("model").GetString());
    }

    private static async Task<WebApplication> StartFakeProviderAsync()
    {
        FakeProviderObservation.Reset();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.Run(async context =>
        {
            var body = await new StreamReader(context.Request.Body, Encoding.UTF8)
                .ReadToEndAsync(context.RequestAborted);
            FakeProviderObservation.Record(context.Request.Method, context.Request.Path,
                context.Request.Headers.Authorization.ToString(), body);
            if (!HttpMethods.IsPost(context.Request.Method) || context.Request.Path != "/v1/chat/completions")
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await context.Response.WriteAsJsonAsync(new
            {
                id = "chatcmpl-generational-acceptance",
                @object = "chat.completion",
                created = 0,
                model = "fake-model",
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        message = new { role = "assistant", content = ResponseMarker },
                        finish_reason = "stop",
                    },
                },
                usage = new { prompt_tokens = 4, completion_tokens = 1, total_tokens = 5 },
            }, context.RequestAborted);
        });
        await app.StartAsync();
        return app;
    }

    private static async Task WaitForHealthAsync(Process owner, int port)
    {
        using var client = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(2),
        };
        for (var attempt = 0; attempt < 300; attempt++)
        {
            if (owner.HasExited)
                throw new InvalidOperationException($"Socket Owner exited early with code {owner.ExitCode}.");
            try
            {
                using var response = await client.GetAsync("/health");
                if (response.StatusCode == HttpStatusCode.OK) return;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // Owner chưa bind xong; health chỉ là điều kiện để bắt đầu request acceptance.
            }
            await Task.Delay(100);
        }
        throw new TimeoutException("Socket Owner did not become healthy within 30 seconds.");
    }

    private static async Task WriteProcessOutputAsync(string evidence, Task<string>? stdout, Task<string>? stderr)
    {
        if (stdout is not null)
            File.WriteAllText(Path.Combine(evidence, "owner-stdout.log"), await stdout.WaitAsync(TimeSpan.FromSeconds(5)));
        if (stderr is not null)
            File.WriteAllText(Path.Combine(evidence, "owner-stderr.log"), await stderr.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static void CopyTrace(string data, string evidence, string name)
    {
        var source = Path.Combine(data, name);
        if (File.Exists(source)) File.Copy(source, Path.Combine(evidence, name), overwrite: true);
    }

    private static void WriteSummary(string evidence, Dictionary<string, object?> summary) =>
        File.WriteAllText(Path.Combine(evidence, "summary.json"),
            JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed record RequestEvidence(int ClientStatusCode, bool UpstreamForcedStream,
        int UpstreamRequestCount, string? UpstreamMethod, string? UpstreamPath,
        bool UpstreamProviderAuthenticated, string? UpstreamModel);

    private static int ReadConfiguredPort(string data)
    {
        var options = new DbContextOptionsBuilder<RouterBalancingDbContext>()
            .UseSqlite($"Data Source={Path.Combine(data, "router-balancing.db")}")
            .Options;
        using var settings = new AppSettingsService(new AcceptanceDbContextFactory(options));
        return settings.Port;
    }

    private sealed class AcceptanceDbContextFactory(DbContextOptions<RouterBalancingDbContext> options)
        : IDbContextFactory<RouterBalancingDbContext>
    {
        public RouterBalancingDbContext CreateDbContext() => new(options);
    }

    private static class FakeProviderObservation
    {
        private static readonly object Gate = new();
        private static int _requestCount;
        private static string? _method;
        private static string? _path;
        private static string? _authorization;
        private static string? _body;

        public static void Reset()
        {
            lock (Gate)
            {
                _requestCount = 0;
                _method = null;
                _path = null;
                _authorization = null;
                _body = null;
            }
        }

        public static void Record(string method, string path, string authorization, string body)
        {
            lock (Gate)
            {
                _requestCount++;
                _method = method;
                _path = path;
                _authorization = authorization;
                _body = body;
            }
        }

        public static (int RequestCount, string? Method, string? Path, string? Authorization, string? Body) Snapshot()
        {
            lock (Gate) return (_requestCount, _method, _path, _authorization, _body);
        }
    }
}
