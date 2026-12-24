using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Security;
using RouterBalancing.Core.Server;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Storage;

namespace router_balancing_test.Update;

/// <summary>Seed fake provider/client key rồi chứng minh request và prompt/completion trong dataset.</summary>
internal static class ComponentRequestProbe
{
    public static async Task<ComponentRequestEvidence> SendAsync(string dataDirectory, int publicPort,
        string datasetDirectory, FakeLlmProvider provider, CancellationToken cancellationToken = default,
        string prompt = "Return the acceptance marker.", string? clientKey = null,
        bool requireDatasetRecord = true)
    {
        if (clientKey is null) clientKey = await SeedAsync(dataDirectory, datasetDirectory, provider, cancellationToken);
        else await WaitForSchemaAsync(dataDirectory, cancellationToken);
        using var client = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{publicPort}"),
            Timeout = TimeSpan.FromSeconds(30),
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", clientKey);
        var requestJson = JsonSerializer.Serialize(new
        {
            model = "fake-model",
            messages = new[] { new { role = "user", content = prompt } },
            stream = false,
        });
        var previousUpstreamCount = provider.SnapshotRequests().Count;
        using var response = await client.PostAsync("/v1/chat/completions",
            new StringContent(requestJson, Encoding.UTF8, "application/json"), cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"Component request returned HTTP {(int)response.StatusCode}.");
        var requestId = response.Headers.GetValues("X-Request-Id").Single();
        using var completion = JsonDocument.Parse(responseBody);
        var responseMarker = completion.RootElement.GetProperty("choices")[0]
            .GetProperty("message").GetProperty("content").GetString();
        if (responseMarker != provider.ResponseMarker)
            throw new InvalidOperationException("Component response marker does not match the fake provider.");

        var upstreamRequests = provider.SnapshotRequests();
        Assert.Equal(previousUpstreamCount + 1, upstreamRequests.Count);
        var upstream = upstreamRequests[^1];
        Assert.Equal("POST", upstream.Method);
        Assert.Equal("/v1/chat/completions", upstream.Path);
        Assert.Equal("Bearer sk-fake-provider", upstream.Authorization);
        using var upstreamJson = JsonDocument.Parse(upstream.Body);
        Assert.Equal("fake-model", upstreamJson.RootElement.GetProperty("model").GetString());
        Assert.True(upstreamJson.RootElement.GetProperty("stream").GetBoolean());
        if (requireDatasetRecord)
        {
            var dataset = await DatasetEvidenceReader.WaitForSingleRecordAsync(datasetDirectory,
                requestId, TimeSpan.FromSeconds(10), cancellationToken);
            DatasetEvidenceReader.AssertPromptAndCompletion(dataset, prompt, provider.ResponseMarker);
        }
        return new ComponentRequestEvidence(requestId, responseMarker, upstream.Path);
    }

    /// <summary>Seed trước khi start process có settings cache; trả client key cho request probe.</summary>
    public static async Task<string> SeedAsync(string dataDirectory, string datasetDirectory,
        FakeLlmProvider provider, CancellationToken cancellationToken = default, bool closeToTray = true)
    {
        await WaitForSchemaAsync(dataDirectory, cancellationToken);
        var options = new DbContextOptionsBuilder<RouterBalancingDbContext>()
            .UseSqlite($"Data Source={Path.Combine(dataDirectory, "router-balancing.db")};Pooling=False")
            .Options;
        var dbFactory = new ProbeDbContextFactory(options);
        var settings = new AppSettingsService(dbFactory);
        settings.Set(SettingsKeys.TransientMaxRetries, 0);
        settings.Set(SettingsKeys.CloseToTray, closeToTray);
        settings.Set(SettingsKeys.DatasetExportEnabled, true);
        settings.Set(SettingsKeys.DatasetExportPath, datasetDirectory);
        var protector = new DpapiSecretProtector();
        await using (var db = dbFactory.CreateDbContext())
        {
            var existing = db.Providers.SingleOrDefault(provider => provider.Identifier == "component-fake");
            if (existing is null)
            {
                db.Providers.Add(new Provider
                {
                    Name = "component-fake-provider",
                    Identifier = "component-fake",
                    BaseUrl = provider.BaseAddress.GetLeftPart(UriPartial.Path).TrimEnd('/'),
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
            }
            else
            {
                existing.BaseUrl = provider.BaseAddress.GetLeftPart(UriPartial.Path).TrimEnd('/');
            }
            await db.SaveChangesAsync(cancellationToken);
        }
        var clientKeys = new ClientKeyService(dbFactory);
        var (_, clientKey) = await clientKeys.CreateAsync(new ClientKeyDraft("component-client", null, null),
            cancellationToken);
        return clientKey;
    }

    public static int ReadConfiguredPort(string dataDirectory)
    {
        var options = new DbContextOptionsBuilder<RouterBalancingDbContext>()
            .UseSqlite($"Data Source={Path.Combine(dataDirectory, "router-balancing.db")};Pooling=False")
            .Options;
        // Mở DB ngay sau khi hard-kill process có thể gặp lock/AV transient (SQLITE_IOERR);
        // retry có backoff thay vì fail gate.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var settings = new AppSettingsService(new ProbeDbContextFactory(options));
                return settings.Port;
            }
            catch (SqliteException) when (attempt < 9)
            {
                Thread.Sleep(500 * (attempt + 1));
            }
        }
    }

    private static async Task WaitForSchemaAsync(string dataDirectory, CancellationToken cancellationToken)
    {
        var databasePath = Path.Combine(dataDirectory, "router-balancing.db");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (File.Exists(databasePath))
                {
                    using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
                    await connection.OpenAsync(cancellationToken);
                    using var command = connection.CreateCommand();
                    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('AppSettings','Providers','ClientKeys')";
                    if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 3) return;
                }
            }
            catch (SqliteException)
            {
                // DB đang migrate/đổi schema; chỉ retry trong deadline.
            }
            await Task.Delay(100, cancellationToken);
        }
        // Timeout phải tự chứng minh hiện trường: DB có tồn tại, nằm ở đâu, data dir có gì.
        string listing;
        try
        {
            listing = Directory.Exists(dataDirectory)
                ? string.Join("; ", Directory.EnumerateFileSystemEntries(dataDirectory, "*", SearchOption.AllDirectories)
                    .Take(20).Select(path => Path.GetRelativePath(dataDirectory, path)))
                : "<data directory missing>";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            listing = $"<listing failed: {ex.Message}>";
        }
        throw new TimeoutException(
            $"Shared schema was not ready within 30 seconds. dataDirectory={dataDirectory} " +
            $"dbExists={File.Exists(databasePath)} listing=[{listing}]");
    }

    private sealed class ProbeDbContextFactory(DbContextOptions<RouterBalancingDbContext> options)
        : IDbContextFactory<RouterBalancingDbContext>
    {
        public RouterBalancingDbContext CreateDbContext() => new(options);
    }
}

internal sealed record ComponentRequestEvidence(string RequestId, string ResponseMarker, string UpstreamPath);
