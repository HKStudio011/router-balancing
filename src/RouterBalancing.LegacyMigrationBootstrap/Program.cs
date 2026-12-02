using RouterBalancing.LegacyMigrationBootstrap;

var stateDirectory = Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY")
    is { Length: > 0 } isolated ? isolated : Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "router-balancing");
var orchestrator = new LegacyMigrationOrchestrator(AppContext.BaseDirectory, stateDirectory,
    new SystemMigrationProcessRunner(), new MigrationOutcomeStore(stateDirectory));
return await orchestrator.RunAsync(CancellationToken.None);
