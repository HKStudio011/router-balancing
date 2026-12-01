using Microsoft.EntityFrameworkCore;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Proxies;
using RouterBalancing.Core.Security;
using RouterBalancing.Core.Storage;
using RouterBalancing.Core.Settings;

namespace RouterBalancing.Core.Providers;

/// <inheritdoc cref="IProviderService"/>
public sealed class ProviderService : IProviderService
{
    private readonly IDbContextFactory<RouterBalancingDbContext> _db;
    private readonly ISecretProtector _protector;
    private readonly IHttpClientFactory _http;
    private readonly ILogService _log;
    private readonly IProviderQuotaGate _quotaGate;
    private readonly IConfigurationChangeNotifier? _notifier;

    /// <inheritdoc/>
    public ProviderService(
        IDbContextFactory<RouterBalancingDbContext> db,
        ISecretProtector protector,
        IHttpClientFactory http,
        ILogService log,
        IProviderQuotaGate quotaGate,
        IConfigurationChangeNotifier? notifier = null)
    {
        _db = db;
        _protector = protector;
        _http = http;
        _log = log;
        _quotaGate = quotaGate;
        _notifier = notifier;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<Provider>> ListAsync(CancellationToken ct = default)
    {
        using var db = _db.CreateDbContext();
        return await db.Providers
            .Include(p => p.Models)
            .Include(p => p.Accounts)
            // Junction proxy phải kèm theo: TestConnectionAsync (D4) dispatch theo entity
            // đã load — thiếu thì provider Test luôn đi Direct dù đã gán proxy.
            .Include(p => p.ProviderProxies)
            .OrderBy(p => p.Id)
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<Provider?> GetAsync(long id, CancellationToken ct = default)
    {
        using var db = _db.CreateDbContext();
        return await db.Providers
            .Include(p => p.Models)
            .Include(p => p.Accounts)
            // Cùng lý do với ListAsync — đường test connection đọc ProviderProxies đã load.
            .Include(p => p.ProviderProxies)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
    }

    /// <inheritdoc/>
    public async Task<Provider> CreateAsync(ProviderDraft draft, CancellationToken ct = default)
    {
        using var db = _db.CreateDbContext();
        // Không có cờ NoKey mà key trống = form chưa điền — chặn ở service boundary (D4);
        // UI đã hiện lỗi accounts.error.keyOrNoKey trước đó
        if (!draft.NoKey && string.IsNullOrWhiteSpace(draft.ApiKey))
        {
            throw new ArgumentException("API key is required unless NoKey is set.");
        }

        var identifier = draft.Identifier.Trim();
        await EnsureNameUsableAsync(db, draft.Name, excludeId: null, ct);
        await EnsureIdentifierUsableAsync(db, identifier, excludeId: null, ct);

        var provider = new Provider
        {
            Name = draft.Name.Trim(),
            Identifier = identifier,
            Type = draft.Type,
            BaseUrl = ProviderUrl.Canonicalize(draft.BaseUrl),
            MaxConcurrent = draft.MaxConcurrent,
        };
        provider.Headers.AddRange(MapHeaderValues(draft.ExtraHeaders)
            .Select(kv => new ProviderHeader { Name = kv.Key, Value = kv.Value }));

        // Key ở create = tạo kèm account "Default" — key sống hoàn toàn ở ProviderAccount (spec §4.2).
        // Luôn tạo đúng 1 account: có key → mã hóa DPAPI; NoKey → cột rỗng (free endpoint, D1/D4)
        provider.Accounts.Add(new ProviderAccount
        {
            Name = "Default",
            ApiKeyEncrypted = draft.NoKey ? string.Empty : _protector.Protect(draft.ApiKey),
            Enabled = true,
            Weight = 100,
        });

        db.Providers.Add(provider);
        await db.SaveChangesAsync(ct);
        _notifier?.Invalidate(["providers", "quota"]);
        return provider;
    }

    /// <inheritdoc/>
    public async Task UpdateAsync(long id, ProviderDraft draft, CancellationToken ct = default)
    {
        using var db = _db.CreateDbContext();
        var provider = await db.Providers.FirstOrDefaultAsync(p => p.Id == id, ct)
            ?? throw new KeyNotFoundException($"Provider {id} not found.");

        var identifier = draft.Identifier.Trim();
        await EnsureNameUsableAsync(db, draft.Name, excludeId: id, ct);
        await EnsureIdentifierUsableAsync(db, identifier, excludeId: id, ct);

        provider.Name = draft.Name.Trim();
        provider.Identifier = identifier;
        provider.Type = draft.Type;
        provider.BaseUrl = ProviderUrl.Canonicalize(draft.BaseUrl);
        provider.MaxConcurrent = draft.MaxConcurrent;
        ApplyHeaders(db, provider, draft.ExtraHeaders);
        // draft.ApiKey bị BỎ QUA khi update — key quản lý ở ProviderAccount (spec §4.2)
        provider.UpdatedAt = DateTimeOffset.UtcNow;

        await db.SaveChangesAsync(ct);
        // Sửa cấu hình = điều kiện gọi upstream đã đổi (baseUrl, header, MaxConcurrent) →
        // cho phép thử lại ngay, không bắt người dùng chờ hết window quota còn lại.
        _quotaGate.Clear(id);
        _notifier?.Invalidate(["providers", "quota"]);
    }

    /// <summary>
    /// Đồng bộ header theo draft: giữ dòng cùng tên (cập nhật value), xoá dòng không còn,
    /// thêm dòng mới. Diff thay vì xoá-tạo cả bảng để tránh tracking conflict khi
    /// key (ProviderId, Name) không đổi trong cùng một SaveChanges.
    /// </summary>
    private static void ApplyHeaders(
        RouterBalancingDbContext db, Provider provider, IReadOnlyList<ExtraHeaderEntry> entries)
    {
        var desired = MapHeaderValues(entries);
        foreach (var existing in provider.Headers.ToList())
        {
            if (desired.Remove(existing.Name, out var value))
            {
                existing.Value = value;
            }
            else
            {
                db.ProviderHeaders.Remove(existing);
            }
        }

        foreach (var (name, value) in desired)
        {
            provider.Headers.Add(new ProviderHeader { Name = name, Value = value });
        }
    }

    /// <summary>
    /// Gộp dòng form thành map key → value (key đã trim, trùng hoa thường last-wins).
    /// Dòng key rỗng bị bỏ qua — form đã validate, nhánh này chỉ phòng service boundary.
    /// </summary>
    private static Dictionary<string, string> MapHeaderValues(IReadOnlyList<ExtraHeaderEntry> entries)
    {
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var name = entry.Key.Trim();
            if (name.Length > 0)
            {
                byName[name] = entry.Value;
            }
        }

        return byName;
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        using var db = _db.CreateDbContext();
        var provider = await db.Providers.FirstOrDefaultAsync(p => p.Id == id, ct)
            ?? throw new KeyNotFoundException($"Provider {id} not found.");

        // Preset free không được xoá (D6) — ẩn nút ở UI chưa đủ, service tự chặn (spec §8.3)
        if (provider.IsPreset)
        {
            throw new InvalidOperationException($"Preset provider {id} cannot be deleted.");
        }

        // FK Models→Providers là ON DELETE CASCADE (xem RouterBalancingDbContext.OnModelCreating)
        // — xóa provider, DB tự xóa models con.
        db.Providers.Remove(provider);
        await db.SaveChangesAsync(ct);
        // Không dọn thì window theo id đã xóa không còn đường clear (gate không biết provider
        // đã biến mất) — id có thể được tái sử dụng ở provider mới.
        _quotaGate.Clear(id);
        _notifier?.Invalidate(["providers", "quota"]);
    }

    /// <inheritdoc/>
    public async Task SetEnabledAsync(long id, bool enabled, CancellationToken ct = default)
    {
        using var db = _db.CreateDbContext();
        var provider = await db.Providers.FirstOrDefaultAsync(p => p.Id == id, ct)
            ?? throw new KeyNotFoundException($"Provider {id} not found.");

        provider.Enabled = enabled;
        provider.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        // Bật/tắt provider là ý định mới của người dùng (vd vừa đổi key rồi bật lại) → clear window.
        _quotaGate.Clear(id);
        _notifier?.Invalidate(["providers", "quota"]);
    }

    /// <inheritdoc/>
    public async Task<ProviderTestResult> TestConnectionAsync(
        Provider provider, string? apiKeyOverride, CancellationToken ct = default)
    {
        var at = DateTimeOffset.UtcNow;
        ProviderTestResult result;
        try
        {
            // apiKeyOverride: null = fallback account enabled đầu tiên; "" = ÉP probe không key
            // (spec free-account D9) — KHÔNG gộp 2 nhánh bằng string.IsNullOrEmpty(apiKeyOverride),
            // vì "" chính là tín hiệu "force no-key" của UI test account.
            // Unprotect PHẢI nằm trong đây: key DPAPI hỏng (CryptographicException) rơi vào
            // catch → fail với lý do, không ném ra UI.
            var account = ProviderKeyResolver.ResolveFirstEnabledAccount(provider);
            string key;
            if (apiKeyOverride is not null)
            {
                key = apiKeyOverride;
            }
            else if (account is not null && !string.IsNullOrEmpty(account.ApiKeyEncrypted))
            {
                key = _protector.Unprotect(account.ApiKeyEncrypted);
            }
            else
            {
                // Không có account, hoặc account no-key (cột rỗng)
                key = string.Empty;
            }

            // Provider Test = test proxy của provider (spec §5.3/D4) — không để account
            // override (D4 tách probe provider vs test account). Key vẫn lấy từ account enabled đầu tiên.
            ProxyTarget.Current.Value = new ProxyTarget(provider, null);
            try
            {
                using var request = ProviderRequestFactory.Create(provider, key ?? string.Empty);
                using var response = await _http.CreateClient(ProviderRequestFactory.HttpClientName)
                    .SendAsync(request, ct);

                result = response.IsSuccessStatusCode
                    ? new ProviderTestResult(true, null, at)
                    : new ProviderTestResult(false, $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}", at);
            }
            finally
            {
                ProxyTarget.Current.Value = null;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            // Timeout/Socket error/URL sai/key DPAPI hỏng → fail với lý do, không ném ra UI
            result = new ProviderTestResult(false, ex.Message, at);
            _log.Warn($"Test connection failed: {ex.Message}");
        }

        // Id == 0 = bản nháp chưa lưu — không có hàng để ghi LastTest*
        if (provider.Id != 0)
        {
            await PersistTestResultAsync(provider.Id, result, ct);
        }

        return result;
    }

    private async Task PersistTestResultAsync(long id, ProviderTestResult result, CancellationToken ct)
    {
        using var db = _db.CreateDbContext();
        var provider = await db.Providers.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (provider is null) return;
        provider.LastTestSuccess = result.Success;
        provider.LastTestAt = result.At;
        provider.LastTestMessage = result.Message;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Chặn tên provider trùng trước SaveChanges để UI nhận lỗi field-level thay vì
    /// <see cref="Microsoft.EntityFrameworkCore.DbUpdateException"/> từ unique index.
    /// So sánh Ordinal (khớp collation BINARY của SQLite): chỉ khác hoa/thường vẫn hợp lệ;
    /// tên đã trim vì service lưu bản trim.
    /// </summary>
    private static async Task EnsureNameUsableAsync(
        RouterBalancingDbContext db, string name, long? excludeId, CancellationToken ct)
    {
        var trimmed = name.Trim();
        var duplicate = await db.Providers.AsNoTracking()
            .AnyAsync(p => p.Name == trimmed
                && (excludeId == null || p.Id != excludeId), ct);
        if (duplicate)
        {
            throw new ProviderValidationException(new Dictionary<string, string>
            {
                [nameof(ProviderDraft.Name)] = "providers.error.duplicateName",
            });
        }
    }

    /// <summary>
    /// Unique + chống segment-trùng (cần DB nên tách khỏi ProviderValidator) —
    /// ném ProviderValidationException mang dict key i18n.
    /// </summary>
    private static async Task EnsureIdentifierUsableAsync(
        RouterBalancingDbContext db, string identifier, long? excludeId, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>();

        var duplicate = await db.Providers.AsNoTracking()
            .AnyAsync(p => p.Identifier == identifier
                && (excludeId == null || p.Id != excludeId), ct);
        if (duplicate)
        {
            errors[nameof(ProviderDraft.Identifier)] = "providers.error.identifierDuplicate";
        }
        else
        {
            // Identifier = segment đầu của model id hiện có (vd model "openai/gpt-4o" của OpenRouter)
            // → client gửi chuỗi đó sẽ bị pin nhầm — so sánh ordinal để không over-reject với SQLite LIKE
            var prefix = identifier + "/";
            var modelIds = await db.Models.AsNoTracking()
                .Where(m => m.ModelId.StartsWith(prefix))
                .Select(m => m.ModelId)
                .ToListAsync(ct);
            if (modelIds.Any(m => m.StartsWith(prefix, StringComparison.Ordinal)))
            {
                errors[nameof(ProviderDraft.Identifier)] = "providers.error.identifierSegmentCollision";
            }
        }

        if (errors.Count > 0)
        {
            throw new ProviderValidationException(errors);
        }
    }
}
