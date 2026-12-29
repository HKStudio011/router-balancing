namespace RouterBalancing.Core.Domain;

/// <summary>
/// Một dòng nhật ký — dùng chung cho app log (Category=App) và
/// request journal/stats (Category=Request) để chỉ cần một bảng.
/// </summary>
public class LogEntry
{
    public long Id { get; set; }

    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;

    public LogSeverity Severity { get; set; }

    public LogCategory Category { get; set; }

    public string Message { get; set; } = string.Empty;

    public long? ProviderId { get; set; }

    public long? ModelId { get; set; }

    /// <summary>Id 8 ký tự của request proxy (RequestId.New) - correlate các dòng cùng request.</summary>
    public string? RequestId { get; set; }

    /// <summary>Thời gian xử lý (ms) — chỉ Category=Request.</summary>
    public int? DurationMs { get; set; }

    public int? PromptTokens { get; set; }

    public int? CompletionTokens { get; set; }

    /// <summary>Client key đã dùng request này - null khi request đi qua khi auth đang mở.</summary>
    public long? ClientKeyId { get; set; }

    public string? ErrorCode { get; set; }

    /// <summary>JSON chi tiết (error body, stack…) — không chứa secret.</summary>
    public string? Details { get; set; }

    /// <summary>Kết quả terminal — null = dòng chưa phải terminal (chưa xong request, hoặc Category=App).</summary>
    public RequestOutcome? Outcome { get; set; }

    /// <summary>Provider key đã dùng cho request — snapshot string để stats không join Providers (rename không vỡ số liệu lịch sử).</summary>
    public string? ProviderKey { get; set; }

    /// <summary>Model key đã dùng cho request — snapshot tại thời điểm request.</summary>
    public string? ModelKey { get; set; }

    /// <summary>
    /// Model thật (lá cuối) tại thời điểm terminal — snapshot string. Null khi request chưa
    /// chọn route (hủy trước attempt) hoặc dữ liệu cũ trước migration → UI hiện "không rõ",
    /// KHÔNG suy diễn từ ModelKey (alias) — spec 005 D2/FR-010.
    /// </summary>
    public string? ResolvedModelKey { get; set; }

    /// <summary>
    /// Combo đã dùng — snapshot tên rename-resilient như ProviderKey. Null khi request đi
    /// thẳng model/pin không qua combo, chưa chọn route, hoặc dữ liệu cũ (spec 005 D4).
    /// </summary>
    public string? ComboKey { get; set; }

    /// <summary>
    /// Account đã dùng — snapshot theo TÊN (rename-resilient như ProviderKey, CHOT plan §2).
    /// Null khi chưa chọn route hoặc dữ liệu cũ (spec 005 D5).
    /// </summary>
    public string? AccountName { get; set; }

    /// <summary>
    /// Nguồn gây hủy — chỉ mang giá trị khi Outcome=Cancelled (Upstream hiếm: hệ thống hủy
    /// do lỗi upstream, journal vẫn Error). Null khi không phải cancel, nguồn chưa biết,
    /// hoặc dữ liệu cũ → "không rõ" (spec 005 D3).
    /// </summary>
    public RequestCancelSource? CancelSource { get; set; }

    /// <summary>HTTP status trả về client — null khi request không tới bước response (timeout, cancel…).</summary>
    public int? HttpStatus { get; set; }
}
