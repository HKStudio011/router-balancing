using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.SocketOwner.Handoff;

/// <summary>Snapshot đã redact của handoff lease và work counters ở cả hai generations.</summary>
public sealed record HandoffObservabilitySnapshot(
    Guid HandoffId,
    ulong HandoffEpoch,
    HandoffLifecycleState State,
    Guid DispatchOwnerGenerationId,
    GenerationStatus Old,
    GenerationStatus New,
    string? FailureReason);
