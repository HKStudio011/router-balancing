using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Storage;
using RouterBalancing.Core.Tools;

namespace RouterBalancing.Core.Settings;

/// <inheritdoc cref="IAppSettingsService"/>
public interface IReloadableSettings
{
    /// <summary>Nạp lại cache từ shared database sau invalidation liên process.</summary>
    void Reload();
}

/// <inheritdoc cref="IAppSettingsService"/>
public sealed class AppSettingsService : IAppSettingsService, IReloadableSettings, IDisposable
{
    private readonly IDbContextFactory<RouterBalancingDbContext> _db;
    private readonly Dictionary<string, string> _cache = new();

    // ProxyHost đọc cache song song với thread gọi Set — Dictionary không
    // thread-safe, mọi truy cập _cache (kể cả nạp ở ctor) phải qua lock này.
    private readonly object _cacheLock = new();

    private bool _disposed;

    public event Action? SettingsChanged;

    public AppSettingsService(IDbContextFactory<RouterBalancingDbContext> db)
    {
        _db = db;
        using var context = _db.CreateDbContext();
        lock (_cacheLock)
        {
            foreach (var row in context.AppSettings.AsNoTracking())
            {
                _cache[row.Key] = row.ValueJson;
            }
        }
    }

    public string Language => Get(SettingsKeys.Language, "auto");

    public string Theme => Get(SettingsKeys.Theme, "system");

    // DEBUG: default port +100 (8417) — chạy song song app Release (8317) không tranh
    // port; giá trị user đã lưu trong settings vẫn thắng, khi đó PortSelector tự tìm port trống.
#if DEBUG
    public int Port => Get(SettingsKeys.Port, 8417);
#else
    public int Port => Get(SettingsKeys.Port, 8317);
#endif

    public bool LanAccess => Get(SettingsKeys.LanAccess, false);

    public bool CloseToTray => Get(SettingsKeys.CloseToTray, true);

    public bool StartWithWindows => Get(SettingsKeys.StartWithWindows, false);

    public bool NotifyErrors => Get(SettingsKeys.NotifyErrors, true);

    public int ProviderProbeTimeoutSec => Get(SettingsKeys.ProviderProbeTimeoutSec, 60);

    public int LogRetentionDays => Get(SettingsKeys.LogRetentionDays, 90);

    public int StatsErrorRateThreshold => Get(SettingsKeys.StatsErrorRateThreshold, 10);

    public int TransientMaxRetries => Get(SettingsKeys.TransientMaxRetries, 5);

    public int TransientBackoffBaseMs => Get(SettingsKeys.TransientBackoffBaseMs, 1000);

    public int UpstreamIdleTimeoutSec => Get(SettingsKeys.UpstreamIdleTimeoutSec, 0);

    // 120s = mặc định cooldown quota provider; chỉ là fallback vì OpenCode Zen free tier
    // không gửi Retry-After (probe 2026-11-03). Data burst thực tế: median 56s, p90 315s.
    public int ProviderQuotaBlockSec => Get(SettingsKeys.ProviderQuotaBlockSec, 120);

    public string OpenCodeConfigPath =>
        OpenCodeConfigPaths.Expand(Get<string?>(SettingsKeys.OpenCodeConfigPath, null));

    public bool DatasetExportEnabled => Get(SettingsKeys.DatasetExportEnabled, false);

    // Đường dẫn dataset giữ nguyên văn (không Expand như OpenCodeConfigPath): việc mở rộng `~`
    // và suy ra thư mục mặc định trong AppData thuộc về tầng Dataset, để UI và writer dùng chung một logic.
    public string DatasetExportPath => Get(SettingsKeys.DatasetExportPath, "");

    public int DatasetRetentionDays => Get(SettingsKeys.DatasetRetentionDays, 0);

    public T Get<T>(string key, T defaultValue = default!)
    {
        bool found;
        string? json;
        lock (_cacheLock)
        {
            found = _cache.TryGetValue(key, out json);
        }
        // Deserialize ngoài lock: string bất biến nên an toàn, tránh giữ lock khi parse
        return found ? JsonSerializer.Deserialize<T>(json!)! : defaultValue;
    }

    public void Set<T>(string key, T value)
    {
        var json = JsonSerializer.Serialize(value);
        lock (_cacheLock)
        {
            // Ghi đồng bộ: SQLite local rất nhanh, và lỗi phải nổi lên cho UI toast thay vì nuốt.
            // Persist trước, cache sau: nếu SaveChanges ném thì cache giữ nguyên giá trị cũ
            // → cache và DB không âm thầm lệch nhau, event cũng không phát.
            Persist(key, json);
            _cache[key] = json;
        }
        // Phát ngoài lock: subscriber chậm không giữ lock chặn thread đọc khác
        SettingsChanged?.Invoke();
    }

    /// <inheritdoc/>
    public void Reload()
    {
        using var context = _db.CreateDbContext();
        lock (_cacheLock)
        {
            _cache.Clear();
            foreach (var row in context.AppSettings.AsNoTracking()) _cache[row.Key] = row.ValueJson;
        }
        // Invalidation qua Owner/Keeper cũng là recovery signal: subscriber chỉ nhận sau khi
        // cache mới đã hoàn tất, và không bị giữ _cacheLock như local Set.
        SettingsChanged?.Invoke();
    }

    private void Persist(string key, string json)
    {
        using var db = _db.CreateDbContext();
        var entity = db.AppSettings.Find(key);
        if (entity is null)
        {
            db.AppSettings.Add(new AppSetting { Key = key, ValueJson = json });
        }
        else
        {
            entity.ValueJson = json;
        }
        db.SaveChanges();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}
