using System.Text;
using RouterBalancing.Core.Logging;

namespace RouterBalancing.Core.Engine;

/// <summary>
/// Triển khai <see cref="IApiMonitorStore"/>: ring 50 record — thêm theo thứ tự thấy lần đầu,
/// record đổi State được đẩy lên đầu (activity-feed) + tiêu thụ
/// <see cref="ITraceFeed.Published"/> để lấy State/Status/Success/CompletedAt (H4 authoritative).
/// Mọi entry point bọc try/catch + log — không bao giờ ném exception ra caller (contract fail-open).
/// </summary>
public sealed class ApiMonitorStore : IApiMonitorStore
{
    /// <summary>Số record tối đa giữ lại — ring độc lập (Live Trace giữ ring 60 riêng).</summary>
    private const int RingCap = 50;

    /// <summary>Cap body hiển thị — prompt/response/error dài hơn bị cắt + marker (chống row multi-MB).</summary>
    private const int BodyCap = 64 * 1024;

    private const string TruncateMarker = "[truncated]";

    private readonly object _gate = new();
    private readonly List<ApiCallRecord> _calls = [];
    private readonly ILogService _log;
    private readonly TimeProvider _time;
    private readonly TimeZoneInfo _zone;

    private long _todayTokens;
    private string? _remoteGeneration;
    private DateTimeOffset _remoteGenerationTime;
    private readonly Dictionary<string, RemoteGeneration> _remoteGenerations = new(StringComparer.Ordinal);
    private readonly Dictionary<(string GenerationId, DateOnly Day), long> _remoteDailyTokens = new();
    private readonly Dictionary<string, DateOnly> _remoteTokenDays = new(StringComparer.Ordinal);
    private DateOnly _today;

    /// <summary>Tạo store và đăng ký ngay vào feed để nhận vòng đời request.</summary>
    /// <param name="feed">Feed trace — nguồn H1–H4 cho State/Status/Success/CompletedAt.</param>
    /// <param name="log">Log service — mọi lỗi (kể cả subscriber nổ) chỉ về đây, không ra caller.</param>
    /// <param name="time">Chỉ quyết định "hôm nay" của <see cref="TodayTokens"/> (không dùng DateTime.Now).</param>
    /// <param name="zone">
    /// Múi giờ quyết định "hôm nay" của <see cref="TodayTokens"/> — mặc định
    /// <see cref="TimeZoneInfo.Utc"/> nên call site cũ giữ nguyên nghĩa.
    /// </param>
    public ApiMonitorStore(ITraceFeed feed, ILogService log, TimeProvider time, TimeZoneInfo? zone = null)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(time);

        _log = log;
        _time = time;
        _zone = zone ?? TimeZoneInfo.Utc;
        _today = LocalDate(time.GetUtcNow());

        // Why: Publish chạy trên thread endpoint/dispatcher — multicast delegate dừng ở
        // subscriber nổ, nên nếu handler này nổ thì publish sẽ nổ caller (H4 xung quanh).
        // Toàn bộ handler bọc try/catch + log → monitor không bao giờ làm request nổ.
        feed.Published += OnPublished;
    }

    /// <inheritdoc />
    public event Action Changed = delegate { };
    public event Action<ApiCallRecord>? RecordChanged;

    /// <inheritdoc />
    public long TodayTokens
    {
        get
        {
            lock (_gate)
            {
                // Reset Ở CẢ GETTER: tile "Token hôm nay" phải đọc đúng ngày hiện tại của múi
                // ngay sau nửa đêm giờ máy, kể cả khi chưa có RecordResponse nào của ngày mới.
                try
                {
                    RollToday();
                }
                catch (Exception ex)
                {
                    // Fail-open: TimeProvider nổ thì trả counter hiện có, không nổ UI
                    SafeLog(nameof(TodayTokens), ex);
                }
                return _todayTokens
                       + (_remoteGeneration is null
                           ? 0
                           : _remoteDailyTokens.GetValueOrDefault((_remoteGeneration, _today)));
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ApiCallRecord> Snapshot()
    {
        lock (_gate)
        {
            var snapshot = _calls.ToArray();
            // List giữ thứ tự activity (state-change mới nhất nằm cuối) → đảo lại để UI hiển thị trên đầu
            Array.Reverse(snapshot);
            return snapshot;
        }
    }

    /// <inheritdoc />
    public ApiCallRecord? Find(string requestId)
    {
        lock (_gate)
        {
            var index = _calls.FindIndex(c => c.RequestId == requestId);
            return index >= 0 ? _calls[index] : null;
        }
    }

    /// <inheritdoc />
    public void StartRequest(string requestId, string model, byte[] promptBody)
    {
        try
        {
            var prompt = DecodeCapped(promptBody);
            lock (_gate)
            {
                var index = _calls.FindIndex(c => c.RequestId == requestId);
                if (index < 0)
                {
                    Add(Skeleton(requestId, model, _time.GetUtcNow(), prompt));
                }
                else
                {
                    // Upsert tại chỗ — không reorder ring. State KHÔNG đụng: enqueue chạy trước
                    // hook H1 nên DispatchStarted có thể về trước StartRequest — không được
                    // downgrade Running → Queued; sau khi record tồn tại chỉ feed mới đổi State.
                    _calls[index] = _calls[index] with
                    {
                        Model = model,
                        StartedAt = _time.GetUtcNow(),
                        PromptBody = prompt,
                    };
                }
            }
        }
        catch (Exception ex)
        {
            SafeLog(nameof(StartRequest), ex);
        }

        InvokeChanged(Find(requestId));
    }

    /// <inheritdoc />
    public void RecordResponse(string requestId, int? promptTokens, int? completionTokens,
        DateTimeOffset? firstTokenAt, string? responseBody)
    {
        try
        {
            var body = Truncate(responseBody);
            lock (_gate)
            {
                var index = GetOrCreate(requestId, string.Empty, _time.GetUtcNow());
                _calls[index] = _calls[index] with
                {
                    PromptTokens = promptTokens,
                    CompletionTokens = completionTokens,
                    FirstTokenAt = firstTokenAt,
                    ResponseBody = body,
                    // 2xx sau khi đã retry qua lỗi → error body cũ hết nghĩa
                    ErrorBody = null,
                };

                // "Token hôm nay" theo ngày UTC của TimeProvider — reset khi đổi ngày.
                // Đếm riêng ring: record có thể bị evict nhưng token vẫn thuộc hôm nay.
                RollToday();
                _todayTokens += (promptTokens ?? 0) + (completionTokens ?? 0);
            }
        }
        catch (Exception ex)
        {
            SafeLog(nameof(RecordResponse), ex);
        }

        InvokeChanged(Find(requestId));
    }

    /// <summary>Nhập snapshot một generation; replay đúng event không cộng lại token.</summary>
    public void ImportRemote(MonitorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            var generation = _remoteGenerations.TryGetValue(snapshot.GenerationId, out var state)
                ? state : AddRemoteGeneration(snapshot.GenerationId);
            if (snapshot.EventId <= generation.LastEventId) return;
            generation.LastEventId = snapshot.EventId;
            RollToday();
            // Relay giao từng generation theo thứ tự event; generation nhận sau cùng là generation đang xem.
            if (_remoteGeneration is null || snapshot.OccurredAt > _remoteGenerationTime)
            {
                if (_remoteGeneration != snapshot.GenerationId)
                {
                    _calls.Clear();
                    _remoteTokenDays.Clear();
                }
                _remoteGeneration = snapshot.GenerationId;
                _remoteGenerationTime = snapshot.OccurredAt;
            }
            else if (!string.Equals(_remoteGeneration, snapshot.GenerationId, StringComparison.Ordinal)) return;
            var incoming = snapshot.Record;
            var index = GetOrCreate(incoming.RequestId, incoming.Model, incoming.StartedAt);
            var current = _calls[index];
            var day = LocalDate(snapshot.OccurredAt);
            var tokens = (long)(incoming.PromptTokens ?? 0) + (incoming.CompletionTokens ?? 0);
            var currentTokens = (long)(current.PromptTokens ?? 0) + (current.CompletionTokens ?? 0);
            if (_remoteTokenDays.TryGetValue(incoming.RequestId, out var previousDay))
                AddRemoteTokens(snapshot.GenerationId, previousDay, -currentTokens);
            AddRemoteTokens(snapshot.GenerationId, day, tokens);
            if (tokens == 0) _remoteTokenDays.Remove(incoming.RequestId);
            else _remoteTokenDays[incoming.RequestId] = day;
            _calls[index] = current with
            {
                PromptTokens = incoming.PromptTokens,
                CompletionTokens = incoming.CompletionTokens,
                FirstTokenAt = incoming.FirstTokenAt,
                PromptBody = incoming.PromptBody,
                ResponseBody = incoming.ResponseBody,
                ErrorBody = incoming.ErrorBody,
            };
        }
        InvokeChanged(Find(snapshot.Record.RequestId));
    }

    private void AddRemoteTokens(string generationId, DateOnly day, long delta)
    {
        if (delta == 0) return;
        var key = (generationId, day);
        _remoteDailyTokens[key] = _remoteDailyTokens.GetValueOrDefault(key) + delta;
    }

    private RemoteGeneration AddRemoteGeneration(string generationId)
    {
        while (_remoteGenerations.Count >= 50) _remoteGenerations.Remove(_remoteGenerations.Keys.First());
        var state = new RemoteGeneration();
        _remoteGenerations.Add(generationId, state);
        return state;
    }

    private sealed class RemoteGeneration
    {
        public ulong LastEventId { get; set; }
    }

    /// <inheritdoc />
    public void RecordError(string requestId, int status, string? errorBody)
    {
        try
        {
            var body = Truncate(errorBody);
            lock (_gate)
            {
                var index = GetOrCreate(requestId, string.Empty, _time.GetUtcNow());
                _calls[index] = _calls[index] with
                {
                    ErrorBody = body,
                    // status 0 = lỗi mạng (không có HTTP status) → Status null, kind "network"
                    Status = status > 0 ? status : null,
                    FailureKind = status > 0 ? "http" : "network",
                    // Why KHÔNG đụng State: walk 429 → attempt sau → 2xx phải kết thúc Done,
                    // nên chỉ feed H4 (Finished/Canceled) mới chốt State (H4 authoritative)
                };
            }
        }
        catch (Exception ex)
        {
            SafeLog(nameof(RecordError), ex);
        }

        InvokeChanged(Find(requestId));
    }

    /// <summary>
    /// Nhận event từ feed: tạo skeleton nếu chưa có record, rồi map trạng thái qua
    /// <see cref="LifecycleMapping"/> (một nguồn duy nhất — audit §2) + merge field theo stage.
    /// </summary>
    /// <param name="e">Event trace vừa được publish.</param>
    private void OnPublished(TraceEvent e)
    {
        try
        {
            lock (_gate)
            {
                var index = GetOrCreate(e.RequestId, e.Model, e.At);
                var current = _calls[index];
                // State đến từ MỘT nguồn duy nhất LifecycleMapping (audit §2 + D1/D10):
                // Parked sau khi từng dispatch → Waiting (không treo Running); stage lạ →
                // null → giữ state hiện có (fail-open, như nhánh `_` cũ).
                var mapped = LifecycleMapping.MonitorState(e, current.State) ?? current.State;
                var updated = e.Stage switch
                {
                    // Received: skeleton vừa tạo ở trên đã đúng (Queued); record có sẵn chỉ merge
                    // ClientKeyId — cùng luật "không đè giá trị đã có" của
                    // RequestJournalWriter.MergeClientKeyId: priority-update (RequestQueue.
                    // PublishPriorityUpdate) cũng phát stage Received với ClientKeyId=null, nên
                    // null KHÔNG được xóa id đã lấy từ Received đầu tiên của ProxyApp.
                    // State KHÔNG đụng — re-publish G2/G3 không được demote Running → Queued.
                    TraceStage.Received => current with { ClientKeyId = e.ClientKeyId ?? current.ClientKeyId },
                    TraceStage.DispatchStarted => current with
                    {
                        State = mapped,
                        Mode = e.Mode,
                    },
                    // Attempt cuối thắng: attempt mới nhất đè route; prompt/mode giữ nguyên
                    TraceStage.Attempt => current with
                    {
                        State = mapped,
                        Combo = e.Route?.Combo,
                        Provider = e.Route?.Provider,
                        Account = e.Route?.Account,
                    },
                    TraceStage.Finished => current with
                    {
                        State = mapped,
                        // Status null (lỗi mạng) giữ status tạm do RecordError ghi, không đè
                        Status = e.Status ?? current.Status,
                        Success = e.Success,
                        CompletedAt = e.At,
                    },
                    TraceStage.Canceled => current with
                    {
                        State = mapped,
                        CompletedAt = e.At,
                        // Nguồn cancel (spec 005 D3): nguồn điểm phát (RequestCancelService/
                        // WithdrawPending) publish TRƯỚC event terminal H4 (FIFO feed) —
                        // nguồn ĐẦU TIÊN thắng, event H4 (null hoặc fallback Client/Upstream)
                        // không đè nguồn đã biết — cùng luật "không đè giá trị đã có" của
                        // ClientKeyId.
                        CancelSource = current.CancelSource ?? e.CancelSource,
                    },
                    // Parked (D1): state qua LifecycleMapping — từng dispatch → Waiting;
                    // chưa dispatch giữ Queued; đã terminal không hồi sinh
                    TraceStage.Parked => current with { State = mapped },
                    _ => current,
                };

                // Activity-feed: chỉ đổi State MỚI mới đưa record lên đầu ring (cuối _calls) —
                // update không đổi state (Received/Parked/Attempt đè route) giữ vị trí first-seen
                if (updated.State == current.State)
                {
                    _calls[index] = updated;
                }
                else
                {
                    _calls.RemoveAt(index);
                    _calls.Add(updated);
                }
            }
        }
        catch (Exception ex)
        {
            SafeLog("Published", ex);
        }

        InvokeChanged();
    }

    /// <summary>
    /// Tìm index record; thiếu thì tạo skeleton (Queued) + evict nếu vượt ring.
    /// Gọi khi đang giữ <see cref="_gate"/> — trả về index để upsert tại chỗ (giữ first-seen).
    /// </summary>
    private int GetOrCreate(string requestId, string model, DateTimeOffset startedAt)
    {
        var index = _calls.FindIndex(c => c.RequestId == requestId);
        if (index >= 0)
            return index;

        Add(Skeleton(requestId, model, startedAt, promptBody: null));
        return _calls.Count - 1;
    }

    /// <summary>
    /// Thêm record vào cuối ring (activity-order) và drop bớt nếu vượt cap —
    /// cuối list = hoạt động mới nhất (vừa thấy hoặc vừa đổi state).
    /// </summary>
    private void Add(ApiCallRecord record)
    {
        _calls.Add(record);
        // Ít hoạt động nhất luôn đứng đầu list → drop từ đầu cho tới khi về cap
        while (_calls.Count > RingCap)
        {
            var removed = _calls[0];
            _calls.RemoveAt(0);
            _remoteTokenDays.Remove(removed.RequestId);
        }
    }

    /// <summary>
    /// Reset bộ đếm nếu đã sang ngày mới CỦA MÚI <c>_zone</c> (mặc định UTC) — nguồn sự thật duy
    /// nhất cho quy tắc "Token hôm nay"; gọi từ cả <see cref="TodayTokens"/> và
    /// <see cref="RecordResponse"/> (getter phải tự reset để tile không hiển thị tổng của hôm qua).
    /// Gọi khi đang giữ <see cref="_gate"/>.
    /// </summary>
    private void RollToday()
    {
        var today = LocalDate(_time.GetUtcNow());
        if (today != _today)
        {
            _today = today;
            _todayTokens = 0;
            _remoteDailyTokens.Clear();
            _remoteTokenDays.Clear();
        }
    }

    /// <summary>Ngày lịch (wall-clock) của <paramref name="now"/> tại múi <c>_zone</c>.</summary>
    private DateOnly LocalDate(DateTimeOffset now)
    {
        // Why không dùng now.Date: TimeProvider.System luôn trả offset 0 nên now.Date chỉ là
        // ngày UTC — trên máy UTC+7 counter sẽ reset trễ 7 giờ (bug thực tế). Phải quy đổi
        // sang múi được inject rồi mới lấy ngày.
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now.UtcDateTime, _zone));
    }

    /// <summary>Record mới ở trạng thái Queued — khung dùng chung cho StartRequest/feed/upsert.</summary>
    private static ApiCallRecord Skeleton(string requestId, string model, DateTimeOffset startedAt,
        string? promptBody) =>
        new(requestId, model, startedAt, ApiCallState.Queued,
            FirstTokenAt: null, CompletedAt: null, Status: null, Success: null, FailureKind: null,
            PromptTokens: null, CompletionTokens: null, Combo: null, Provider: null, Account: null,
            Mode: null, PromptBody: promptBody, ResponseBody: null, ErrorBody: null);

    /// <summary>Cắt body vượt cap + marker — một helper chung cho prompt/response/error.</summary>
    private static string? Truncate(string? value)
    {
        if (value is null || value.Length <= BodyCap)
            return value;
        // Đã qua DecodeCapped/tee (marker nằm cuối, tổng không vượt cap + marker) → giữ nguyên:
        // cắt lần nữa sẽ cắt vào giữa marker sinh "[t[truncated]" (marker 2 phần) —
        // điều phối với handler để marker xuất hiện đúng 1 lần
        if (value.Length <= BodyCap + TruncateMarker.Length
            && value.EndsWith(TruncateMarker, StringComparison.Ordinal))
            return value;
        return value[..BodyCap] + TruncateMarker;
    }

    /// <summary>
    /// Decode UTF-8 TRƯỚC khi cap: chỉ đọc tối đa <see cref="BodyCap"/> byte đầu rồi mới
    /// chuyển string — body nhiều MB không sinh string tạm ~2× kích thước (trước đây
    /// GetString toàn bộ rồi mới cắt). Byte cắt rơi giữa chuỗi multi-byte → ký tự thay thế
    /// U+FFFD (chấp nhận). Output ≤ <see cref="BodyCap"/> ký tự + marker; marker
    /// <c>[truncated]</c> xuất hiện đúng 1 lần khi body bị cắt.
    /// </summary>
    /// <param name="body">Body UTF-8 thô (prompt/error) — có thể nhiều MB.</param>
    internal static string DecodeCapped(byte[] body)
    {
        var cut = Math.Min(body.Length, BodyCap);
        var text = Encoding.UTF8.GetString(body, 0, cut);
        return body.Length > cut ? text + TruncateMarker : text;
    }

    /// <summary>
    /// Fire <see cref="Changed"/> NGOÀI lock: subscriber (UI render) không được giữ lock —
    /// tránh deadlock; bọc try/catch để subscriber nổ không lan ra caller
    /// (multicast delegate dừng ở subscriber nổ nên bọc cả chuỗi).
    /// </summary>
    private void InvokeChanged(ApiCallRecord? record = null)
    {
        try
        {
            Changed?.Invoke();
            if (record is not null) RecordChanged?.Invoke(record);
        }
        catch (Exception ex)
        {
            SafeLog(nameof(Changed), ex);
        }
    }

    /// <summary>Ghi lỗi ra log — chính log nổ cũng không được phá contract fail-open.</summary>
    private void SafeLog(string operation, Exception ex)
    {
        try
        {
            _log.Error($"ApiMonitorStore: {operation} failed", ex);
        }
        catch
        {
            // intentional swallow — không còn chỗ report nào an toàn hơn (mirror TraceFeed.Publish)
        }
    }
}
