using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RouterBalancing.Core.Server;
using RouterBalancing.Core.Storage;

namespace router_balancing_test.Server;

public sealed class ClientKeyAuthCacheTests
{
    [Fact]
    public async Task GetEnabled_OlderRefreshCompletesLast_DoesNotOverwriteNewerSnapshot()
    {
        using var db = new TestDb();
        DbInitializer.Initialize(db.CreateFactory());
        var keys = new ClientKeyService(db.CreateFactory());
        var (key, _) = await keys.CreateAsync(new ClientKeyDraft("refresh-race", 10, 100));
        var interceptor = new CoordinatedReadInterceptor();
        using var cache = new ClientKeyAuthCache(
            new InterceptedFactory(db.DbPath, interceptor), keys);
        Assert.Single(cache.GetEnabled());
        interceptor.Armed = true;
        cache.Invalidate();

        var olderRefresh = Task.Run(cache.GetEnabled);
        await interceptor.FirstReadBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await keys.SetEnabledAsync(key.Id, false);
        var newerSnapshot = await Task.Run(cache.GetEnabled);
        Assert.Empty(newerSnapshot);

        interceptor.AllowFirstReadReturn.Set();
        await olderRefresh.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(cache.GetEnabled());
    }

    private sealed class InterceptedFactory(string databasePath, CoordinatedReadInterceptor interceptor)
        : IDbContextFactory<RouterBalancingDbContext>
    {
        public RouterBalancingDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<RouterBalancingDbContext>()
                .UseSqlite($"Data Source={databasePath};Pooling=False")
                .AddInterceptors(interceptor)
                .Options);
    }

    private sealed class CoordinatedReadInterceptor : DbCommandInterceptor
    {
        private int _reads;
        public bool Armed { get; set; }
        public TaskCompletionSource FirstReadBlocked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim AllowFirstReadReturn { get; } = new(false);

        public override InterceptionResult DataReaderDisposing(DbCommand command,
            DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            if (Armed && command.CommandText.Contains("ClientKeys", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Increment(ref _reads) == 1)
            {
                FirstReadBlocked.TrySetResult();
                AllowFirstReadReturn.Wait(TimeSpan.FromSeconds(10));
            }
            return base.DataReaderDisposing(command, eventData, result);
        }
    }
}
