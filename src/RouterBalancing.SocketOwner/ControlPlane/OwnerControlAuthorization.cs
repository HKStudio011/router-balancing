using Grpc.Core;

namespace RouterBalancing.SocketOwner.ControlPlane;

/// <summary>Owner operations có role authority khác nhau.</summary>
public enum OwnerOperation
{
    /// <summary>Đọc observability.</summary>
    ReadObservability,
    /// <summary>Hủy public request.</summary>
    CancelRequest,
    /// <summary>Đổi priority public request.</summary>
    SetPriority,
    /// <summary>Invalidate cấu hình trên Keepers.</summary>
    InvalidateConfiguration,
    /// <summary>Prepare handoff từ payload đã revalidate.</summary>
    PrepareHandoff,
    /// <summary>Activate/retire generation, chỉ Owner nội bộ được phép.</summary>
    ActivateGeneration,
    /// <summary>Shutdown Owner theo explicit user action.</summary>
    ShutdownOwner,
}

/// <summary>Phân quyền role/owner-epoch cho Owner control boundary.</summary>
public static class OwnerControlAuthorization
{
    /// <summary>Từ chối stale epoch và mọi operation ngoài role allowlist.</summary>
    public static void Authorize(OwnerRoleConnection connection, Guid expectedEpoch, OwnerOperation operation)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (expectedEpoch == Guid.Empty || connection.OwnerEpoch != expectedEpoch)
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Owner connection is stale."));
        var allowed = connection.Role switch
        {
            OwnerRole.Ui => operation is OwnerOperation.ReadObservability
                or OwnerOperation.CancelRequest or OwnerOperation.SetPriority
                or OwnerOperation.InvalidateConfiguration or OwnerOperation.ShutdownOwner,
            OwnerRole.Updater => operation is OwnerOperation.ReadObservability
                or OwnerOperation.PrepareHandoff,
            _ => false,
        };
        if (!allowed)
            throw new RpcException(new Status(StatusCode.PermissionDenied,
                "The operation is not authorized for this role."));
    }
}
