using System.Security.Cryptography;
using System.Text;
using Grpc.Core;

namespace RouterBalancing.Contracts.Keeper.V1;

/// <summary>Ủy quyền capability và generation cho từng internal RPC.</summary>
public static class CapabilityAuthorization
{
    /// <summary>
    /// So sánh capability bằng fixed-time comparison rồi kiểm tra generation.
    /// Exception không chứa capability hoặc secret để tránh lộ qua logs.
    /// </summary>
    public static void Authorize(string expectedCapability, string? presentedCapability,
        string expectedGenerationId, string presentedGenerationId)
    {
        ArgumentException.ThrowIfNullOrEmpty(expectedCapability);
        ArgumentException.ThrowIfNullOrEmpty(expectedGenerationId);

        var authorized = !string.IsNullOrEmpty(presentedCapability)
            && CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expectedCapability),
                Encoding.UTF8.GetBytes(presentedCapability));
        if (!authorized)
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Internal capability rejected."));
        if (string.IsNullOrEmpty(presentedGenerationId))
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Generation is not authorized for this operation."));
        if (!string.Equals(expectedGenerationId, presentedGenerationId, StringComparison.Ordinal))
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Generation is not authorized for this operation."));
    }
}
