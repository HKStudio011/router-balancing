namespace RouterBalancing.Core.Engine;

/// <summary>Snapshot monitor kèm thời điểm phát sinh để phân biệt ngày và replay theo generation.</summary>
public sealed record MonitorSnapshot(string GenerationId, ulong EventId, DateTimeOffset OccurredAt, ApiCallRecord Record);
