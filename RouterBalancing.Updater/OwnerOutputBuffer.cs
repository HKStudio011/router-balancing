using System.Diagnostics;
using System.Text;

namespace RouterBalancing.Updater;

/// <summary>Drain Owner output theo events; snapshot không chờ EOF từ descendants.</summary>
internal sealed class OwnerOutputBuffer : IDisposable
{
    private readonly StringBuilder _stdout = new();
    private readonly StringBuilder _stderr = new();

    internal OwnerOutputBuffer(Process owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        owner.OutputDataReceived += (_, args) =>
        {
            if (args.Data is not null) lock (_stdout) _stdout.AppendLine(args.Data);
        };
        owner.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not null) lock (_stderr) _stderr.AppendLine(args.Data);
        };
        owner.BeginOutputReadLine();
        owner.BeginErrorReadLine();
    }

    internal string Snapshot()
    {
        lock (_stdout) lock (_stderr)
            return $"STDOUT\n{_stdout}\nSTDERR\n{_stderr}";
    }

    public void Dispose()
    {
        // Không ReadToEnd/WaitForExit: descendant giữ pipe handles cũng không chặn cleanup.
    }
}
