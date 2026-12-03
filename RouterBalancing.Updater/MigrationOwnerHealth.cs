using Grpc.Core;
using RouterBalancing.Contracts.Keeper.V1;

namespace RouterBalancing.Updater;

/// <summary>Authenticated Owner/Keeper health theo expected release và process lifetime.</summary>
internal static class MigrationOwnerHealth
{
    internal static async Task<GenerationStatus> WaitAsync(Func<bool> ownerExited,
        Func<Task<GenerationStatus>> getStatus, string expectedReleaseId, TimeSpan timeout,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(ownerExited);
        ArgumentNullException.ThrowIfNull(getStatus);
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (ownerExited())
            {
                log?.Invoke("Owner exited before becoming healthy.");
                throw new InvalidOperationException("Owner exited before becoming healthy.");
            }
            try
            {
                var status = await getStatus().WaitAsync(TimeSpan.FromSeconds(2));
                if (!string.Equals(status.ReleaseId, expectedReleaseId, StringComparison.Ordinal))
                {
                    log?.Invoke($"Unexpected release: {status.ReleaseId}; expected={expectedReleaseId}");
                    throw new InvalidOperationException("Owner returned a different generation identity.");
                }
                if (status.DispatchAllowed)
                {
                    log?.Invoke($"Healthy release={status.ReleaseId}");
                    return status;
                }
                log?.Invoke($"Not dispatch-ready release={status.ReleaseId}");
            }
            catch (Exception ex) when (ex is InvalidDataException or RpcException or TimeoutException)
            {
                log?.Invoke($"Health retry: {ex.Message}");
            }
            if (DateTime.UtcNow >= deadline)
            {
                log?.Invoke("Health deadline exceeded.");
                throw new TimeoutException("Owner did not become healthy within the migration deadline.");
            }
            await Task.Delay(100);
        }
    }
}
