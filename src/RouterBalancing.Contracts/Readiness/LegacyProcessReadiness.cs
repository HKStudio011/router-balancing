using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RouterBalancing.Contracts.Readiness;

/// <summary>Chờ legacy App expose health endpoint trên listener thuộc chính process vừa start.</summary>
[SupportedOSPlatform("windows")]
public static class LegacyProcessReadiness
{
    /// <summary>Chờ tới khi process còn sống và một listener của PID trả HTTP 200 tại <c>/health</c>.</summary>
    /// <exception cref="InvalidOperationException">Process thoát trước khi healthy.</exception>
    /// <exception cref="TimeoutException">Không có health evidence trong thởi hạn.</exception>
    public static async Task WaitAsync(Process process, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(process);
        var deadline = DateTime.UtcNow + timeout;
        using var client = new HttpClient();
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
                throw new InvalidOperationException($"Legacy App exited with code {process.ExitCode} before becoming healthy.");

            foreach (var port in GetListeningPorts(process.Id))
            {
                try
                {
                    using var response = await client.GetAsync($"http://127.0.0.1:{port}/health", cancellationToken)
                        .WaitAsync(TimeSpan.FromSeconds(1), cancellationToken);
                    if (response.StatusCode == HttpStatusCode.OK) return;
                }
                catch (Exception ex) when (ex is HttpRequestException or TimeoutException)
                {
                    // Listener vừa bind có thể chưa sẵn sàng; tiếp tục tới deadline.
                }
            }
            await Task.Delay(100, cancellationToken);
        }
        throw new TimeoutException("Legacy App did not expose a healthy listener before the readiness deadline.");
    }

    /// <summary>Liệt kê listener TCP IPv4 thuộc đúng PID, dùng cho owned-health và acceptance.</summary>
    public static IEnumerable<int> GetListeningPorts(int processId)
    {
        var size = 0;
        var result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0);
        if (result != 0 && result != 122) throw new InvalidOperationException($"Cannot enumerate TCP listeners: {result}.");
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            result = GetExtendedTcpTable(buffer, ref size, false, 2, 3, 0);
            if (result != 0) throw new InvalidOperationException($"Cannot enumerate TCP listeners: {result}.");
            var count = Marshal.ReadInt32(buffer);
            var rowSize = Marshal.SizeOf<TcpRowOwnerPid>();
            var ports = new SortedSet<int>();
            for (var index = 0; index < count; index++)
            {
                var row = Marshal.PtrToStructure<TcpRowOwnerPid>(buffer + 4 + index * rowSize);
                if (row.OwningProcessId != processId) continue;
                ports.Add((int)((row.LocalPort & 0xff) << 8 | (row.LocalPort >> 8) & 0xff));
            }
            return ports;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddress;
        public uint LocalPort;
        public uint RemoteAddress;
        public uint RemotePort;
        public uint OwningProcessId;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr tcpTable, ref int size, bool sort,
        int ipVersion, int tableClass, uint reserved);
}
