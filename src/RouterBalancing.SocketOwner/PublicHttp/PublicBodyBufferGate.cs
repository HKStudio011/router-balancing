namespace RouterBalancing.SocketOwner.PublicHttp;

/// <summary>Giới hạn request/body bytes đang buffer trước generation admission.</summary>
public sealed class PublicBodyBufferGate
{
    private const int MaxBuffers = 256;
    private const long MaxBytes = 256L * 1024 * 1024;
    private readonly object _sync = new();
    private int _count;
    private long _bytes;

    /// <summary>Reserve một buffer slot; null khi hết capacity.</summary>
    public Lease? TryAcquire()
    {
        lock (_sync)
        {
            if (_count >= MaxBuffers) return null;
            _count++;
            return new Lease(this);
        }
    }

    /// <summary>Lease trả slot/bytes trên mọi terminal path.</summary>
    public sealed class Lease(PublicBodyBufferGate gate) : IDisposable
    {
        private long _length;
        private bool _disposed;

        /// <summary>Cộng bytes vừa đọc; false nếu vượt global cap.</summary>
        public bool Write(int count)
        {
            lock (gate._sync)
            {
                if (count < 0 || gate._bytes + count > MaxBytes) return false;
                gate._bytes += count;
                _length += count;
                return true;
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_disposed) return;
            lock (gate._sync)
            {
                gate._count--;
                gate._bytes -= _length;
            }
            _disposed = true;
        }
    }
}
