namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Owner/Keeper cleanup chưa xác nhận xong; cấm restore và cấm RolledBack.</summary>
public sealed class LegacyOwnerCleanupFailedException(string message) : Exception(message);
