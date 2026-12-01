using Microsoft.EntityFrameworkCore;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Storage;

namespace router_balancing_test.Processes;

/// <summary>Kiểm tra hai process writers dùng chung SQLite WAL mà không đổi schema.</summary>
public sealed class UiConfigurationParityTests
{
    [Fact]
    public async Task TwoFactories_CanWriteConfigurationRowsThroughSharedWalDatabase()
    {
        using var database = new TestDb();
        var firstFactory = database.CreateFactory();
        var secondFactory = database.CreateFactory();
        DbInitializer.Initialize(firstFactory);

        await WriteProviderAsync(firstFactory, "owner-writer");
        await WriteProviderAsync(secondFactory, "keeper-writer");

        await using var verification = firstFactory.CreateDbContext();
        var journalMode = verification.Database.SqlQueryRaw<string>("PRAGMA journal_mode;").AsEnumerable().Single();
        var names = verification.Providers.Select(provider => provider.Name).ToList();
        Assert.Equal("wal", journalMode, ignoreCase: true);
        Assert.Contains("owner-writer", names);
        Assert.Contains("keeper-writer", names);
    }

    private static async Task WriteProviderAsync(
        IDbContextFactory<RouterBalancingDbContext> factory, string name)
    {
        await using var context = factory.CreateDbContext();
        context.Providers.Add(new Provider { Name = name, BaseUrl = "https://example.invalid" });
        await context.SaveChangesAsync();
    }
}
