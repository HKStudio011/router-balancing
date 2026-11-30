using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.Handoff;
using RouterBalancing.SocketOwner.PublicHttp;

try
{
    var values = ParseArguments(args);
    string Required(string name) => values.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value)
        ? value : throw new ArgumentException($"Missing {name} argument.");
    var generationDirectory = Path.GetFullPath(Required("--generation-dir"));
    var releaseId = Path.GetFileName(generationDirectory);
    var generationsRoot = Directory.GetParent(generationDirectory)?.FullName
        ?? throw new InvalidOperationException("Generation directory has no parent.");
    GenerationPackageInspector.Validate(generationDirectory, generationsRoot, releaseId,
        Required("--package"), Required("--signature"), Required("--public-key"));
    var port = values.TryGetValue("--port", out var configuredPort)
        ? int.Parse(configuredPort) : 5280;
    using var registry = new GenerationClientRegistry();
    using var processes = new GenerationProcessRegistry();
    var generationId = Guid.NewGuid();
    var launch = GenerationProcessSupervisor.CreateLaunch(generationId, generationDirectory,
        initializeStorage: true);
    var process = await GenerationProcessSupervisor.StartAsync(launch);
    processes.Register(process);
    await registry.RegisterAsync(generationId, launch.PipeName, launch.Capability);
    var coordinator = new GenerationHandoffCoordinator(registry,
        new HandoffJournal(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "router-balancing", "handoff-journal.json")));
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.ConfigureKestrel(options => options.ListenLocalhost(port,
        listen => listen.Protocols = HttpProtocols.Http1AndHttp2));
    builder.Logging.ClearProviders();
    var app = builder.Build();
    PublicRequestEndpoints.Map(app, registry);
    app.Lifetime.ApplicationStopping.Register(() => coordinator.Current?.RequireRecovery(
        "Socket Owner is stopping; no speculative request replay is allowed."));
    await app.RunAsync();
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Socket Owner startup failed: {ex.Message}");
    return 1;
}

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
