using Microsoft.EntityFrameworkCore;
using RouterBalancing.Core.Storage;

namespace RouterBalancing.Core.Server;

/// <summary>Dòng match auth từ snapshot — record nhỏ cho hot path, không giữ entity EF.</summary>
public sealed record ClientKeyAuthInfo(long Id, string KeyHash, int? RatePerMinute, int? TokensPerMinute);

/// <summary>
/// Snapshot key đang enabled trong RAM: request không đụng DB, chỉ reload khi
/// <see cref="IClientKeyService.KeysChanged"/> — UI CRUD key có hiệu lực ngay, không restart proxy (spec §4.1).
/// </summary>
public sealed class ClientKeyAuthCache : IDisposable
{
    private readonly IDbContextFactory<RouterBalancingDbContext> _db;
    private readonly IClientKeyService _keys;
    private readonly object _gate = new();
    private ClientKeyAuthInfo[]? _snapshot;
    private long _generation;
    private bool _dirty = true;
    private bool _disposed;

    public ClientKeyAuthCache(IDbContextFactory<RouterBalancingDbContext> db, IClientKeyService keys)
    {
        _db = db;
        _keys = keys;
        _keys.KeysChanged += OnKeysChanged;
    }

    public ClientKeyAuthInfo[] GetEnabled()
    {
        long generation;
        lock (_gate)
        {
            if (_snapshot is not null && !_dirty) return _snapshot;
            // Capture generation cùng lúc clear dirty: refresh chỉ được commit nếu không có
            // invalidation mới sau query, kể cả khi một refresh khác đã clear dirty trước.
            generation = _generation;
            _dirty = false;
        }

        // Đọc DB ngoài lock (không giữ lock khi I/O); nếu trong lúc đọc có KeysChanged nữa thì
        // _dirty vẫn true và snapshot cũ được giữ, lần gọi sau sẽ đọc lại — không bao giờ nuốt invalidate.
        ClientKeyAuthInfo[] fresh;
        try
        {
            using var db = _db.CreateDbContext();
            fresh = db.ClientKeys.AsNoTracking()
                .Where(k => k.Enabled)
                .OrderBy(k => k.Id)
                .Select(k => new ClientKeyAuthInfo(k.Id, k.KeyHash, k.RatePerMinute, k.TokensPerMinute))
                .ToArray();
        }
        catch
        {
            // Đọc lỗi: bật lại _dirty nếu không snapshot cũ (có thể thiếu invalidate) sẽ phục vụ
            // mãi tới CRUD kế tiếp — đúng lỗi "nuốt invalidate" mà fix này chặn.
            lock (_gate) { _dirty = true; }
            throw;
        }

        lock (_gate)
        {
            // Chỉ generation mới nhất được ghi snapshot: refresh cũ không thể ghi đè bản mới
            // chỉ vì refresh mới đã clear _dirty. Nếu chưa có snapshot, trả fresh cho caller
            // nhưng giữ dirty để lần gọi sau đọc lại thay vì đánh dấu bản cũ là clean.
            if (!_dirty && generation == _generation)
                _snapshot = fresh;
            return _snapshot ?? fresh;
        }
    }

    /// <summary>Đánh dấu snapshot cũ sau invalidation từ Owner process khác.</summary>
    public void Invalidate() => SetDirty();

    private void OnKeysChanged() => SetDirty();

    private void SetDirty()
    {
        lock (_gate)
        {
            _generation++;
            _dirty = true;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Không unsubscribe = restart proxy nhiều lần giữ delegate vào cache đã chết (leak)
        _keys.KeysChanged -= OnKeysChanged;
    }
}
