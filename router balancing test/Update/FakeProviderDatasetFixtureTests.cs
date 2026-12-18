using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RouterBalancing.Core.Dataset;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Proxies;
using RouterBalancing.Core.Security;
using RouterBalancing.Core.Server;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Storage;

namespace router_balancing_test.Update;

public sealed class FakeProviderDatasetFixtureTests
{
    [Fact]
    public async Task NonStreamClient_ForcedSseUpstream_WritesPromptAndAggregatedCompletionOnce()
    {
        var db = new TestDb();
        var exportDirectory = Directory.CreateTempSubdirectory("rb-component-dataset-").FullName;
        await using var provider = new FakeLlmProvider(useSse: true);
        await provider.StartAsync();
        WebApplication? app = null;
        DatasetSink? datasetSink = null;
        try
        {
            DbInitializer.Initialize(db.CreateFactory());
            var settings = new AppSettingsService(db.CreateFactory());
            settings.Set(SettingsKeys.TransientMaxRetries, 0);
            settings.Set(SettingsKeys.DatasetExportEnabled, true);
            settings.Set(SettingsKeys.DatasetExportPath, exportDirectory);
            var log = new LogService(db.CreateFactory());
            datasetSink = new DatasetSink(settings, log, TimeProvider.System);
            var protector = new DpapiSecretProtector();
            await using (var context = db.CreateFactory().CreateDbContext())
            {
                context.Providers.Add(new Provider
                {
                    Name = "fake-provider",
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
                await context.SaveChangesAsync();
            }

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton<IAppSettingsService>(settings);
            builder.Services.AddSingleton<ILogService>(log);
            builder.Services.AddSingleton<IClientKeyService>(new ClientKeyService(db.CreateFactory()));
            builder.Services.AddSingleton<IDbContextFactory<RouterBalancingDbContext>>(db.CreateFactory());
            builder.Services.AddSingleton<IDatasetSink>(datasetSink);
            ProxyApp.ConfigureServices(builder, protector, new DirectProxyPool());
            app = builder.Build();
            ProxyApp.ConfigurePipeline(app);
            await app.StartAsync();
            var client = app.GetTestClient();
            const string prompt = "Return the acceptance marker.";
            using var response = await client.PostAsync("/v1/chat/completions",
                new StringContent($"{{\"model\":\"fake-model\",\"messages\":[{{\"role\":\"user\",\"content\":\"{prompt}\"}}],\"stream\":false}}",
                    Encoding.UTF8, "application/json"));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var requestId = response.Headers.GetValues("X-Request-Id").Single();
            var responseBody = await response.Content.ReadAsStringAsync();
            using var completion = JsonDocument.Parse(responseBody);
            Assert.Equal(provider.ResponseMarker, completion.RootElement.GetProperty("choices")[0]
                .GetProperty("message").GetProperty("content").GetString());

            var providerRequest = Assert.Single(await provider.WaitForRequestCountAsync(1, TimeSpan.FromSeconds(5)));
            Assert.Equal("POST", providerRequest.Method);
            Assert.Equal("/v1/chat/completions", providerRequest.Path);
            Assert.Equal("Bearer sk-fake-provider", providerRequest.Authorization);
            using var upstream = JsonDocument.Parse(providerRequest.Body);
            Assert.Equal("fake-model", upstream.RootElement.GetProperty("model").GetString());
            Assert.True(upstream.RootElement.GetProperty("stream").GetBoolean());

            var evidence = await DatasetEvidenceReader.WaitForSingleRecordAsync(exportDirectory,
                requestId, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            DatasetEvidenceReader.AssertPromptAndCompletion(evidence, prompt, provider.ResponseMarker);
        }
        finally
        {
            if (app is not null) await app.DisposeAsync();
            if (datasetSink is not null) await datasetSink.DisposeAsync();
            db.Dispose();
            if (Directory.Exists(exportDirectory)) Directory.Delete(exportDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task FakeProvider_CountsUnexpectedRouteInTotalRequests()
    {
        await using var provider = new FakeLlmProvider(useSse: false);
        await provider.StartAsync();
        using var client = new HttpClient { BaseAddress = provider.BaseAddress };

        using var wrong = await client.GetAsync("/not-the-chat-endpoint");
        using var chat = await client.PostAsync("/v1/chat/completions",
            new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.OK, chat.StatusCode);
        Assert.Equal(2, provider.SnapshotRequests().Count);
        Assert.Equal("/v1/chat/completions", provider.SnapshotRequests()[1].Path);
    }

    [Fact]
    public void DatasetReader_DuplicateRequestIdsAreRejected()
    {
        var directory = Directory.CreateTempSubdirectory("rb-dataset-duplicate-");
        try
        {
            const string record = """{"request_id":"duplicate","messages":[{"role":"user","content":"prompt"}],"completion":{"choices":[{"message":{"role":"assistant","content":"response"}}]}}""";
            File.WriteAllText(Path.Combine(directory.FullName, "requests-2026-01-01.jsonl"), record + "\n");
            File.WriteAllText(Path.Combine(directory.FullName, "requests-large-2026-01-01.jsonl"), record + "\n");

            Assert.Throws<InvalidDataException>(() => DatasetEvidenceReader.ReadSingleRecord(directory.FullName, "duplicate"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void DatasetReader_ReadsExternalizedSourceDocuments()
    {
        var directory = Directory.CreateTempSubdirectory("rb-dataset-payload-");
        try
        {
            var payload = Path.Combine(directory.FullName, "payloads", "2026-01-01", "export-1");
            Directory.CreateDirectory(payload);
            File.WriteAllText(Path.Combine(payload, "request.json"),
                """[{"role":"user","content":"prompt"}]""");
            File.WriteAllText(Path.Combine(payload, "completion.json"),
                """{"choices":[{"message":{"role":"assistant","content":"response"}}]}""");
            File.WriteAllText(Path.Combine(directory.FullName, "requests-payload-2026-01-01.jsonl"),
                """{"request_id":"external","documents":{"request":"payloads/2026-01-01/export-1/request.json","completion":"payloads/2026-01-01/export-1/completion.json"}}""" + "\n");

            var evidence = DatasetEvidenceReader.ReadSingleRecord(directory.FullName, "external");
            DatasetEvidenceReader.AssertPromptAndCompletion(evidence, "prompt", "response");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
