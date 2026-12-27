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
    StartupTrace("ProcessStarted");
    var bootstrap = await KeeperBootstrap.ReadAsync(Console.OpenStandardInput());
    StartupTrace("BootstrapRead");
    var protector = new DpapiSecretProtector();
    var options = new DbContextOptionsBuilder<RouterBalancingDbContext>()
        .UseSqlite($"Data Source={StoragePathProvider.GetDatabasePath()}")
        .Options;
    var factory = new KeeperDbContextFactory(options);
    if (bootstrap.MigrateDatabase)
    {
        DbInitializer.Initialize(factory, protector, StartupTrace);
    }
    else
    {
        using var db = factory.CreateDbContext();
        if (!db.Database.GetAppliedMigrations().Any())
            throw new InvalidOperationException("Shared schema is not initialized; storage-owner migration is required.");
    }
    StartupTrace("DatabaseReady");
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
    StartupTrace("ServicesConfigured");
    var app = builder.Build();
    StartupTrace("HostBuilt");
    // Đăng ký projection trước request đầu tiên để không bỏ mất StartRequest/RecordResponse.
    _ = app.Services.GetRequiredService<KeeperControlService>();
    app.MapGrpcService<KeeperRequestService>();
    app.MapGrpcService<KeeperControlService>();
    StartupTrace("HostStarting");
    await app.RunAsync();
    return 0;
}
catch (Exception ex)
{
    StartupTrace("Failure=" + ex.Message);
    Console.Error.WriteLine($"Keeper startup failed: {ex.Message}");
    return 1;
}

static void StartupTrace(string stage)
{
    try
    {
        var directory = StoragePathProvider.GetDataDirectory();
        Directory.CreateDirectory(directory);
        File.AppendAllText(Path.Combine(directory, "keeper-startup-trace.log"),
            $"{DateTime.UtcNow:O} {stage}{Environment.NewLine}");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        // Trace không được thay đổi startup outcome.
    }
}

internal sealed class KeeperDbContextFactory(DbContextOptions<RouterBalancingDbContext> options)
    : IDbContextFactory<RouterBalancingDbContext>
{
    public RouterBalancingDbContext CreateDbContext() => new(options);
}
