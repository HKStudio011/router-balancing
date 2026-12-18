using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RouterBalancing.SocketOwner.ControlPlane;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.Handoff;
using RouterBalancing.SocketOwner.PublicHttp;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Core.Logging;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("Socket Owner named-pipe hosting requires Windows.");
    return 1;
}

using var ownerMutex = new Mutex(initiallyOwned: false, "router-balancing-owner", out var ownerCreated);
if (!ownerCreated)
{
    Console.Error.WriteLine("Another Socket Owner instance is already running.");
    return 1;
}

GenerationProcessHandle? initialKeeper = null;
try
{
    var values = ParseArguments(args);
    string Required(string name) => values.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value)
        ? value : throw new ArgumentException($"Missing {name} argument.");
    var generationDirectory = Path.GetFullPath(Required("--generation-dir"));
    StartupTrace("ArgumentsParsed");
    var currentPayload = values.TryGetValue("--current-payload", out var currentValue)
        && bool.Parse(currentValue);
    var releaseId = currentPayload
        ? GenerationPackageInspector.ValidateCurrentPayload(generationDirectory).ReleaseId
        : Path.GetFileName(generationDirectory);
    if (!currentPayload)
    {
        var generationsRoot = Directory.GetParent(generationDirectory)?.FullName
            ?? throw new InvalidOperationException("Generation directory has no parent.");
        GenerationPackageInspector.ValidateTrusted(generationDirectory, generationsRoot, releaseId,
            Required("--package"), Required("--signature"));
    }
    StartupTrace("PackageValidated");
    var port = values.TryGetValue("--port", out var configuredPort)
        ? int.Parse(configuredPort) : 5280;
    using var registry = new GenerationClientRegistry();
    using var processes = new GenerationProcessRegistry();
    var generationId = Guid.NewGuid();
    if (values.TryGetValue("--attach-keeper", out var attachValue) && bool.Parse(attachValue))
    {
        StartupTrace("KeeperAttaching");
        var reconnect = await GenerationReconnect.ReadAsync(Console.OpenStandardInput());
        generationId = reconnect.GenerationId;
        await registry.RegisterAsync(generationId, reconnect.PipeName, reconnect.Capability,
            reconnect.ReleaseId, reconnect.ProcessStartedUtcTicks);
        StartupTrace("KeeperAttached");
    }
    else
    {
        var launch = GenerationProcessSupervisor.CreateLaunch(generationId, generationDirectory,
            initializeStorage: true, releaseId: releaseId);
        StartupTrace("KeeperStarting");
        initialKeeper = await GenerationProcessSupervisor.StartAsync(launch);
        StartupTrace("KeeperStarted");
        processes.Register(initialKeeper);
        await registry.RegisterAsync(generationId, launch.PipeName, launch.Capability,
            launch.ReleaseId, launch.ProcessStartedUtcTicks);
        StartupTrace("KeeperRegistered");
    }
    var coordinator = new GenerationHandoffCoordinator(registry,
        new HandoffJournal(Path.Combine(RuntimeDataDirectory(), "handoff-journal.json")));
    await coordinator.RecoverAsync();
    StartupTrace("CoordinatorRecovered");
    var ownerPipe = "router-balancing-owner";
    var roleBootstrap = new OwnerRoleBootstrap(Path.Combine(RuntimeDataDirectory(), "runtime"));
    await roleBootstrap.RotateAsync();
    var roles = new Dictionary<OwnerRole, OwnerRoleConnection>
    {
        [OwnerRole.Ui] = await roleBootstrap.IssueAsync(OwnerRole.Ui, ownerPipe),
        [OwnerRole.Updater] = await roleBootstrap.IssueAsync(OwnerRole.Updater, ownerPipe),
    };
    StartupTrace("RolesIssued");
    var control = new RouterBalancing.SocketOwner.ControlPlane.OwnerControlService(registry, coordinator);
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseNamedPipes(options => options.CurrentUserOnly = true);
    builder.WebHost.ConfigureKestrel(options =>
    {
        if (values.TryGetValue("--lan-access", out var lanAccess) && bool.Parse(lanAccess))
            options.Listen(System.Net.IPAddress.Any, port, listen => listen.Protocols = HttpProtocols.Http1AndHttp2);
        else
            options.ListenLocalhost(port, listen => listen.Protocols = HttpProtocols.Http1AndHttp2);
        options.ListenNamedPipe(ownerPipe, listen => listen.Protocols = HttpProtocols.Http2);
    });
    builder.Services.AddSingleton<IReadOnlyDictionary<OwnerRole, OwnerRoleConnection>>(roles);
    builder.Services.AddSingleton<OwnerRoleAuthorizationInterceptor>();
    builder.Services.AddGrpc(options => options.Interceptors.Add<OwnerRoleAuthorizationInterceptor>());
    builder.Services.AddSingleton(control);
    builder.Services.AddSingleton<OwnerControlGrpcService>();
    builder.Services.AddSingleton<GenerationUpdateService>(sp => new GenerationUpdateService(
        registry, coordinator, processes, sp.GetRequiredService<IHostApplicationLifetime>(), port,
        progress: GenerationUpdateService.CreateRuntimeProgress()));
    builder.Logging.ClearProviders();
    var app = builder.Build();
    PublicRequestEndpoints.Map(app, registry);
    app.MapGrpcService<OwnerControlGrpcService>();
    app.Lifetime.ApplicationStopping.Register(() => coordinator.Current?.RequireRecovery(
        "Socket Owner is stopping; no speculative request replay is allowed."));
    StartupTrace("HostStarting");
    await app.RunAsync();
    return 0;
}
catch (Exception ex)
{
    StartupTrace("Failure=" + SensitiveDataRedactor.Redact(ex.Message));
    if (initialKeeper is not null)
    {
        try { await initialKeeper.StopIfIdentityMatchesAsync(); }
        catch (Exception cleanupException)
        {
            Console.Error.WriteLine($"Initial Keeper cleanup failed: {SensitiveDataRedactor.Redact(cleanupException.Message)}");
            return 3;
        }
    }
    Console.Error.WriteLine($"Socket Owner startup failed: {SensitiveDataRedactor.Redact(ex.Message)}");
    return 1;
}

static void StartupTrace(string stage)
{
    try
    {
        var directory = RuntimeDataDirectory();
        Directory.CreateDirectory(directory);
        File.AppendAllText(Path.Combine(directory, "owner-startup-trace.log"), stage + Environment.NewLine);
    }
    catch (IOException)
    {
        // Trace không được thay đổi startup outcome.
    }
}

static string RuntimeDataDirectory() =>
    Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY") is { Length: > 0 } runtime
        ? Path.GetFullPath(runtime)
        : Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY") is { Length: > 0 } data
            ? Path.GetFullPath(data)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "router-balancing");

static Dictionary<string, string> ParseArguments(string[] args)
{
    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var index = 0; index < args.Length; index += 2)
    {
        if (index + 1 >= args.Length) throw new ArgumentException("Owner arguments are incomplete.");
        values.Add(args[index], args[index + 1]);
    }
    return values;
}
