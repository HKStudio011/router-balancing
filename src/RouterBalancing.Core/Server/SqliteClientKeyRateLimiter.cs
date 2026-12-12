using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Storage;

namespace RouterBalancing.Core.Server;

/// <summary>
/// RPM/TPM fixed window 60 giây trong shared SQLite. Mọi Keeper generation cập nhật cùng
/// window bằng một transaction ngắn nguyên tử theo key.
/// </summary>
public sealed class SqliteClientKeyRateLimiter(
    IDbContextFactory<RouterBalancingDbContext> db, TimeProvider time) : IClientKeyRateLimiter
{
    private static readonly TimeSpan WindowLength = TimeSpan.FromSeconds(60);

    /// <inheritdoc />
    public (bool Allowed, int RetryAfterSec) TryEnter(long keyId, int? ratePerMinute, int? tokensPerMinute)
    {
        using var context = db.CreateDbContext();
        using var transaction = BeginWriteTransaction(context);
        var now = time.GetUtcNow();
        var window = GetOrCreate(context, keyId, now);
        if (window is null) return (false, 60);

        (bool Allowed, int RetryAfterSec) result;
        if (tokensPerMinute is int tpm && window.Tokens >= tpm)
            result = (false, RetryAfterSec(now, window));
        else if (ratePerMinute is int rpm && window.Requests + 1 > rpm)
            result = (false, RetryAfterSec(now, window));
        else
        {
            window.Requests++;
            result = (true, 0);
        }

        // Cả denial cũng commit window start/rollover: nếu không, client gửi liên tục sẽ
        // liên tục tạo window mới và Retry-After không bao giờ hết.
        context.SaveChanges();
        transaction.Commit();
        return result;
    }

    /// <inheritdoc />
    public void AddTokens(long keyId, int tokens)
    {
        using var context = db.CreateDbContext();
        using var transaction = BeginWriteTransaction(context);
        var window = GetOrCreate(context, keyId, time.GetUtcNow());
        if (window is null) return;
        window.Tokens += tokens;
        context.SaveChanges();
        transaction.Commit();
    }

    private static ClientKeyRateWindow? GetOrCreate(
        RouterBalancingDbContext context, long keyId, DateTimeOffset now)
    {
        var window = context.ClientKeyRateWindows.SingleOrDefault(row => row.ClientKeyId == keyId);
        if (window is null)
        {
            // Middleware đã xác thực key trước TryEnter. Nếu key bị xóa giữa auth và usage,
            // không mở quota cho request lạ; late token của key đã xóa không còn consumer mới.
            if (!context.ClientKeys.Any(key => key.Id == keyId)) return null;
            window = new ClientKeyRateWindow
            {
                ClientKeyId = keyId,
                WindowStartedAtTicks = now.UtcTicks,
            };
            context.ClientKeyRateWindows.Add(window);
        }
        else if (now - new DateTimeOffset(window.WindowStartedAtTicks, TimeSpan.Zero) >= WindowLength)
        {
            window.WindowStartedAtTicks = now.UtcTicks;
            window.Requests = 0;
            window.Tokens = 0;
        }
        return window;
    }

    private static SqliteTransaction BeginWriteTransaction(RouterBalancingDbContext context)
    {
        context.Database.OpenConnection();
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        // SQLite dùng giá trị này cho cả BEGIN IMMEDIATE: lock contention không được
        // giữ request thread theo default timeout dài hơn năm giây.
        connection.DefaultTimeout = 5;
        var transaction = connection.BeginTransaction(deferred: false);
        context.Database.UseTransaction(transaction);
        return transaction;
    }

    private static int RetryAfterSec(DateTimeOffset now, ClientKeyRateWindow window)
    {
        var startedAt = new DateTimeOffset(window.WindowStartedAtTicks, TimeSpan.Zero);
        return Math.Max(1, (int)Math.Ceiling((startedAt + WindowLength - now).TotalSeconds));
    }
}
