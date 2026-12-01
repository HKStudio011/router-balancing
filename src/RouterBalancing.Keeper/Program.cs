using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Proxies;
using RouterBalancing.Core.Security;
using RouterBalancing.Core.Server;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Storage;
using RouterBalancing.Keeper.Generations;
using RouterBalancing.Keeper.Hosting;
using RouterBalancing.Keeper.Requests;

if (args is not ["--bootstrap-stdin"])
{
    Console.Error.WriteLine("Usage: RouterBalancing.Keeper --bootstrap-stdin");
    return 1;
}

try
{
    var bootstrap = await KeeperBootstrap.ReadAsync(Console.OpenStandardInput());
    var protector = new DpapiSecretProtector();
    var options = new DbContextOptionsBuilder<RouterBalancingDbContext>()
        .UseSqlite($"Data Source={StoragePathProvider.GetDatabasePath()}")
        .Options;
    var factory = new KeeperDbContextFactory(options);
    if (bootstrap.MigrateDatabase)
    {
        DbInitializer.Initialize(factory, protector);
    }
    else
    {
        using var db = factory.CreateDbContext();
        if (!db.Database.GetAppliedMigrations().Any())
            throw new InvalidOperationException("Shared schema is not initialized; storage-owner migration is required.");
    }
    var settings = new AppSettingsService(factory);
    var log = new LogService(factory);
    var clientKeys = new ClientKeyService(factory);
    var proxyPool = new ProxyPool(factory, protector, TimeProvider.System, log);
    var builder = WebApplication.CreateSlimBuilder();
    KeeperGrpcHost.ConfigureBuilder(builder, bootstrap.PipeName, bootstrap: bootstrap);
    builder.Services.AddSingleton<IDbContextFactory<RouterBalancingDbContext>>(factory);
    builder.Services.AddSingleton<IAppSettingsService>(settings);
    builder.Services.AddSingleton<ILogService>(log);
    builder.Services.AddSingleton<IClientKeyService>(clientKeys);
    ProxyApp.ConfigureServices(builder, protector, proxyPool);
    builder.Services.AddSingleton<KeeperRequestService>();
    builder.Services.AddSingleton<KeeperControlService>();
    var app = builder.Build();
    app.MapGrpcService<KeeperRequestService>();
    app.MapGrpcService<KeeperControlService>();
    await app.RunAsync();
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Keeper startup failed: {ex.Message}");
    return 1;
}

internal sealed class KeeperDbContextFactory(DbContextOptions<RouterBalancingDbContext> options)
    : IDbContextFactory<RouterBalancingDbContext>
{
    public RouterBalancingDbContext CreateDbContext() => new(options);
}
