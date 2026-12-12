namespace RouterBalancing.Contracts.Keeper.V1;

/// <summary>Giới hạn byte cho public body và gRPC envelope của Keeper protocol v1.</summary>
public static class KeeperTransportLimits
{
    /// <summary>Body JSON tối đa client được gửi (32 MiB).</summary>
    public const int PublicBodyBytes = 32 * 1024 * 1024;

    /// <summary>
    /// Message protobuf tối đa (40 MiB): public body 32 MiB cộng headroom cho identity,
    /// headers và protobuf framing, không thay đổi public body cap.
    /// </summary>
    public const int MessageBytes = 40 * 1024 * 1024;
}
