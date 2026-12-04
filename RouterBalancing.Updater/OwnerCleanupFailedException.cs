namespace RouterBalancing.Updater;

/// <summary>Lỗi cleanup Owner/candidate phải được bootstrapper diễn giải là RecoveryRequired.</summary>
internal sealed class OwnerCleanupFailedException(string message, Exception? inner = null)
    : Exception(message, inner);
