namespace RouterBalancing.Contracts.Keeper.V1;

/// <summary>Metadata bootstrap được trao đổi qua protected stdin, không qua command line.</summary>
public sealed record GenerationBootstrap(
    string PipeName,
    Guid GenerationId,
    string Capability,
    long ProcessStartedUtcTicks,
    bool MigrateDatabase = false,
    string ReleaseId = "current");
