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
        if (!OpenProcessToken(GetCurrentProcess(), 0x0008, out var token)) return true;
        try
        {
            var elevation = new TokenElevation();
            // Deny-only Administrators vẫn làm CheckTokenMembership=true; TokenElevation mới
            // phân biệt đúng restricted/basic-user token với process elevated thật.
            return !GetTokenInformation(token, 20, ref elevation,
                System.Runtime.InteropServices.Marshal.SizeOf<TokenElevation>(), out _) || elevation.TokenIsElevated != 0;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenElevation
    {
        public int TokenIsElevated;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        ref TokenElevation tokenInformation, int tokenInformationLength, out int returnLength);
}
