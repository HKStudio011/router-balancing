using Grpc.Core;
using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.Updater;

/// <summary>Authenticated Owner/Keeper health theo expected release và process lifetime.</summary>
internal static class MigrationOwnerHealth
{
    internal static async Task<GenerationStatus> WaitAsync(Func<bool> ownerExited,
        Func<Task<GenerationStatus>> getStatus, string expectedReleaseId, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(ownerExited);
        ArgumentNullException.ThrowIfNull(getStatus);
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (ownerExited()) throw new InvalidOperationException("Owner exited before becoming healthy.");
            try
            {
                var status = await getStatus().WaitAsync(TimeSpan.FromSeconds(2));
                if (!string.Equals(status.ReleaseId, expectedReleaseId, StringComparison.Ordinal))
                    throw new InvalidOperationException("Owner returned a different generation identity.");
                if (status.DispatchAllowed) return status;
            }
            catch (Exception ex) when (ex is InvalidDataException or RpcException or TimeoutException)
            {
                // Role/Kestrel chưa sẵn sàng; retry chỉ trong overall deadline.
            }
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Owner did not become healthy within the migration deadline.");
            await Task.Delay(100);
        }
    }
}
