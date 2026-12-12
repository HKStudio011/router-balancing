using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Proxies;
using RouterBalancing.Core.Security;
using RouterBalancing.Core.Server;
using RouterBalancing.Core.Storage;

namespace router_balancing_test.Server;

public sealed class SqliteClientKeyRateLimiterTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
    private readonly TestDb _db = new();
    private readonly IDbContextFactory<RouterBalancingDbContext> _factory;
    private readonly FakeTime _time = new(Start);

    public SqliteClientKeyRateLimiterTests()
    {
        _factory = _db.CreateFactory();
        DbInitializer.Initialize(_factory);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task TryEnter_TwoInstances_ShareRpmWindow()
    {
        var keyId = await SeedKeyAsync(ratePerMinute: 2, tokensPerMinute: null);
        var oldGeneration = CreateLimiter();
        var newGeneration = CreateLimiter();

        Assert.True(oldGeneration.TryEnter(keyId, 2, null).Allowed);
        Assert.True(newGeneration.TryEnter(keyId, 2, null).Allowed);
        var blocked = newGeneration.TryEnter(keyId, 2, null);

        Assert.False(blocked.Allowed);
        Assert.Equal(60, blocked.RetryAfterSec);
    }

    [Fact]
    public async Task AddTokens_CompletionFromOtherInstance_CountsTowardSharedTpm()
    {
        var keyId = await SeedKeyAsync(ratePerMinute: null, tokensPerMinute: 10);
        var oldGeneration = CreateLimiter();
        var newGeneration = CreateLimiter();
        Assert.True(oldGeneration.TryEnter(keyId, null, 10).Allowed);

        newGeneration.AddTokens(keyId, 10);
        var blocked = oldGeneration.TryEnter(keyId, null, 10);

        Assert.False(blocked.Allowed);
        Assert.Equal(60, blocked.RetryAfterSec);
    }

    [Fact]
    public async Task TryEnter_ConcurrentInstances_NeverExceedRpm()
    {
        var keyId = await SeedKeyAsync(ratePerMinute: 25, tokensPerMinute: null);
        var oldGeneration = CreateLimiter();
        var newGeneration = CreateLimiter();
        var allowed = 0;

        Parallel.For(0, 100, index =>
        {
            var limiter = index % 2 == 0 ? oldGeneration : newGeneration;
            if (limiter.TryEnter(keyId, 25, null).Allowed)
                Interlocked.Increment(ref allowed);
        });

        Assert.Equal(25, allowed);
    }

    [Fact]
    public async Task TryEnter_NewInstanceAfterRollover_StartsFreshWindow()
    {
        var keyId = await SeedKeyAsync(ratePerMinute: 1, tokensPerMinute: null);
        Assert.True(CreateLimiter().TryEnter(keyId, 1, null).Allowed);
        Assert.False(CreateLimiter().TryEnter(keyId, 1, null).Allowed);

        _time.Advance(TimeSpan.FromSeconds(60));

        Assert.True(CreateLimiter().TryEnter(keyId, 1, null).Allowed);
    }

    [Fact]
    public async Task ConfigureServices_TwoContainers_SharePersistentWindow()
    {
        var keyId = await SeedKeyAsync(ratePerMinute: 1, tokensPerMinute: null);
        await using var oldGeneration = BuildContainer();
        await using var newGeneration = BuildContainer();

        Assert.True(oldGeneration.Services.GetRequiredService<IClientKeyRateLimiter>()
            .TryEnter(keyId, 1, null).Allowed);
        Assert.False(newGeneration.Services.GetRequiredService<IClientKeyRateLimiter>()
            .TryEnter(keyId, 1, null).Allowed);
    }

    private WebApplication BuildContainer()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(_factory);
        ProxyApp.ConfigureServices(builder, new DpapiSecretProtector(), new DirectProxyPool());
        return builder.Build();
    }

    private SqliteClientKeyRateLimiter CreateLimiter() => new(_factory, _time);

    private async Task<long> SeedKeyAsync(int? ratePerMinute, int? tokensPerMinute)
    {
        using var db = _factory.CreateDbContext();
        var key = new ClientKey
        {
            Name = "shared-window",
            KeyHash = Guid.NewGuid().ToString("N"),
            KeyMask = "sk-test",
            RatePerMinute = ratePerMinute,
            TokensPerMinute = tokensPerMinute,
        };
        db.ClientKeys.Add(key);
        await db.SaveChangesAsync();
        return key.Id;
    }

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now = _now.Add(by);
    }
}
