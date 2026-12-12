using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Usage;

namespace RouterBalancing.Core.Server;

/// <inheritdoc cref="IRequestUsageSink"/>
public sealed class RequestUsageSink(
    IClientKeyService keys,
    IUsageDailyService usage,
    IClientKeyRateLimiter limiter,
    ILogService log) : IRequestUsageSink
{
    public async Task RecordAsync(long? clientKeyId, long? providerAccountId, int promptTokens,
        int completionTokens, CancellationToken ct = default)
    {
        var totalTokens = promptTokens + completionTokens;

        if (clientKeyId is null && providerAccountId is null) return;

        try
        {
            // TPM window là gate thật trong shared SQLite — cộng TRƯỚC để late completion ở
            // generation cũ vẫn chặn request kế tiếp ở generation mới (spec §5/§10).
            // Cùng nằm trong containment: lỗi quota store không được phá response 2xx.
            if (clientKeyId is long keyId && totalTokens > 0)
            {
                try
                {
                    limiter.AddTokens(keyId, totalTokens);
                }
                catch (Exception ex)
                {
                    // Response đã 2xx không được đổi outcome; vẫn tiếp tục usage telemetry
                    // khác để lỗi quota completion không xóa cả audit trail.
                    SafeLog(() => log.Error("Không cộng được token vào rate-limit window.", ex, LogCategory.App));
                }
            }

            if (clientKeyId is long keyIdForDb && totalTokens > 0)
                await keys.RecordTokensAsync(keyIdForDb, promptTokens, completionTokens, ct);

            // Account request được tính cho mọi 2xx, kể cả khi upstream thiếu usage;
            // token chỉ cộng phần parse được (0 nếu thiếu). Client key request đã được
            // middleware đếm lúc auth nên không ghi lại ở đây.
            if (providerAccountId is long accountId)
                await usage.RecordAsync(
                    UsageSubjectKind.ProviderAccount, accountId, requests: 1, tokens: totalTokens, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Client ngắt đúng lúc ghi (race sau khi upstream đã trả xong): request không còn
            // người nhận, DB hủy theo token — không phải lỗi DB (spec §10 chỉ log Error cho
            // lỗi DB thật). Không nuốt im lặng: ghi Debug để còn dấu vết khi soi counter.
            SafeLog(() => log.Write(new LogEntry
            {
                Severity = LogSeverity.Debug,
                Category = LogCategory.Request,
                Message = "Request đã hủy — bỏ qua ghi usage counter.",
                ClientKeyId = clientKeyId,
            }));
        }
        catch (Exception ex)
        {
            // Fail-open: usage là telemetry — DB lỗi không được phá request đã 2xx (spec §10).
            // Category=App (không phải Request): dòng này không có ProviderKey nên bộ lọc
            // nhiễu §2.2.1 sẽ loại nếu để Request — trong khi spec §2.2.1 row 1 coi lỗi
            // DB/usage là alertable.
            SafeLog(() => log.Error("Không ghi được usage counter cho client key/provider account.",
                ex, LogCategory.App));
        }
    }

    /// <summary>
    /// Ghi log best-effort: usage là telemetry, và log dùng chung DB nên có thể hỏng đúng lúc
    /// này — để nó ném ra ngoài sẽ phá fail-open (spec §10). Mirror <c>ApiKeyMiddleware.SafeLogError</c>.
    /// </summary>
    /// <param name="write">Lệnh ghi log cần bọc.</param>
    private static void SafeLog(Action write)
    {
        try
        {
            write();
        }
        catch
        {
            // intentional swallow — không còn chỗ báo an toàn hơn khi chính log đang hỏng.
        }
    }
}
