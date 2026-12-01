using System.Runtime.InteropServices;

namespace RouterBalancing.Updater;

/// <summary>Chỉ unelevated broker được forward final package path tới Owner prepare.</summary>
internal sealed class UnelevatedUpdateBroker
{
    private readonly Func<bool> _isElevated;

    internal UnelevatedUpdateBroker(Func<bool>? isElevated = null) =>
        _isElevated = isElevated ?? DefaultElevationCheck;

    internal Task PrepareOwnerAsync(string finalDirectory, Func<Task> prepareOwner)
    {
        ArgumentException.ThrowIfNullOrEmpty(finalDirectory);
        ArgumentNullException.ThrowIfNull(prepareOwner);
        if (_isElevated())
            throw new InvalidOperationException("An elevated updater cannot call Owner preparation.");
        return prepareOwner();
    }

    private static bool DefaultElevationCheck()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var sid = new byte[64];
        if (!CreateWellKnownSid(26, IntPtr.Zero, sid, out var size)) return true;
        Array.Resize(ref sid, size);
        return CheckTokenMembership(IntPtr.Zero, sid, out var isMember) && isMember;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateWellKnownSid(int sidType, IntPtr domainSid,
        byte[] sid, out int sidSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CheckTokenMembership(IntPtr tokenHandle, byte[] sid,
        [MarshalAs(UnmanagedType.Bool)] out bool isMember);
}
