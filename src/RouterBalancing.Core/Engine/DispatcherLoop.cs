using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Proxies;
using RouterBalancing.Core.Settings;

namespace RouterBalancing.Core.Engine;

/// <summary>
/// Queue-first dispatcher (spec §2.1): chờ event → quét Snapshot → resolve → chọn → TryEnter →
/// Take atomic → serve song song. Thiếu capacity: KHÔNG Take (item ở lại queue — park),
/// scan bỏ qua item park để request khác dispatch sang provider rảnh (HOL fix),
/// chờ <see cref="IRequestQueue.Changed"/> | <see cref="IExecutionList.Exited"/> đánh thức.
/// Đang drain (<see cref="DrainGate.IsDraining"/>): không Take request mới — request đang
/// serve chạy hết, request mới nằm yên trong queue chờ <see cref="DrainGate.Changed"/>.
/// </summary>
public sealed class DispatcherLoop(
    IRequestQueue queue,
    IExecutionList executions,
    IComboResolver resolver,
    IModelSelector selector,
    ProxyRequestHandler handler,
    IProxyPool pool,
    ILogService log,
    ITraceFeed trace,
    IAppSettingsService settings,
    IProviderQuotaGate quotaGate,
    DrainGate drainGate) : BackgroundService
{
    /// <summary>
    /// Số lần đổi exit proxy tối đa cho một request sau IP-abuse 403 (spec §7.3) — mỗi lần
    /// chặn exit vừa dùng rồi thử lại cùng route; hết lượt vẫn bị chặn → gate toàn-provider.
    /// </summary>
    private const int MaxBlockedRetries = 2;

    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly DrainGate _drain = drainGate;

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Subscribe TRƯỚC lần drain đầu — event xảy ra giữa "queue rỗng" và "chờ" không bị mất
        queue.Changed += OnWake;
        executions.Exited += OnWake;
        // DrainGate.Changed: CancelDrain phải wake NGAY để resume dispatch — loop không có
        // timeout nào chờ cờ đổi, thiếu subscribe này thì request kẹt vô hạn sau update fail
        _drain.Changed += OnWake;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    while (await TryDispatchOnceAsync(stoppingToken))
                    {
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Vòng lặp phải sống: item park giữ nguyên vị trí, event sau sẽ retry (spec §4).
                    // try/catch INLINE (không delegate): log (SQLite) ném không được thoát ExecuteAsync —
                    // loop chết = không còn dispatcher nào serve. "log không được làm hỏng request path" (I2)
                    try
                    {
                        log.Error($"Lỗi dispatcher: {ex.Message}", ex, LogCategory.App);
                    }
                    catch
                    {
                        // Nuốt chủ đích: backend log lỗi không được giết dispatcher loop
                    }
                }

                try
                {
                    await _wake.WaitAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            queue.Changed -= OnWake;
            executions.Exited -= OnWake;
            _drain.Changed -= OnWake;
        }
    }

    /// <summary>Event handler — chỉ Release, không làm gì đồng bộ (bắn từ thread khác).</summary>
    private void OnWake() => _wake.Release();

    /// <summary>
    /// Một vòng dispatch. Trả <see langword="true"/> nếu có tiến triển (drain tiếp),
    /// false = không item nào dispatch được (park/rỗng) → chờ event.
    /// </summary>
    private async Task<bool> TryDispatchOnceAsync(CancellationToken ct)
    {
        // Drain cho update: dừng nhận request MỚI trước cả quét — request đang trong queue
        // không bị Take/Resolve, nằm yên chờ CancelDrain (update thất bại) đánh thức
        if (_drain.IsDraining)
            return false;

        // Scan-past-park: quét theo (Priority, Sequence); item park → bỏ qua, GIỮ NGUYÊN vị trí
        // trong line — request chờ capacity provider A không chặn request khác dispatch sang
        // provider rảnh (bug HOL). O(n) resolve mỗi vòng wake — chấp nhận được cho desktop
        // (queue độ tuổi ngắn); KHÔNG cache resolve (YAGNI).
        foreach (var request in queue.Snapshot())
        {
            if (await TryDispatchItemAsync(request, ct))
                return true; // có tiến triển — outer loop quét lại với Snapshot mới
        }
        return false;
    }

    /// <summary>
    /// Dispatch từng item. Trả <see langword="true"/> nếu có tiến triển (dispatch hoặc
    /// complete lỗi resolve/exhaustion); <see langword="false"/> = park (capacity hết —
    /// item ở lại queue chờ <c>Exited</c>/<c>Changed</c>) hoặc item vừa bị gỡ.
    /// </summary>
    private async Task<bool> TryDispatchItemAsync(ProxyRequest request, CancellationToken ct)
    {
        var selection = await resolver.ResolveAsync(request.Model, ct);
        if (selection is SelectionFailure failure)
        {
            // Resolve fail = xong xét — gỡ khỏi queue rồi báo outcome để endpoint ghi lỗi.
            // Log bọc INLINE: log ném (SQLite) KHÔNG được chặn TrySetResult — item đã rời queue
            // mà không outcome = endpoint chờ vĩnh viễn, cancel API trả 404 (I2).
            // GIỮ NGUYÊN thứ tự log → TrySetResult: outcome báo TRƯỚC khi log xong sẽ để endpoint
            // hoàn tất + test xoá file DB trong lúc log còn ghi → IOException.
            if (!queue.TryRemove(request.Id, out _))
                return true; // vừa bị cancel/abort gỡ — bên kia đã báo outcome rồi
            try
            {
                LogResolveFailure(failure);
            }
            catch
            {
                // Nuốt chủ đích: "log không được làm hỏng request path"
            }
            request.Completion.TrySetResult(CreateResolveError(failure));
            return true;
        }

        var success = (SelectionSuccess)selection;
        ApplyQuotaBlocks(success.Candidates, request);

        // Walk exhaustive-failover §3.2: filter → select → TryEnter với exclude = TK đã thử
        // của provider đang xét. NoAccountLeft (snapshot stale — TK bị tắt giữa chừng) →
        // MarkTried(pair) rồi lọc lại; mỗi vòng đánh dấu 1 pair nên hữu hạn.
        ModelCandidate? candidate = null;
        IReadOnlyList<ModelCandidate> remaining = [];
        long accountId;
        while (true)
        {
            remaining = FilterRemaining(success.Candidates, request);
            // Tree prune theo RetryState mỗi vòng — pair đã thử bị g khỏi cây (composition);
            // root==null (flat) → y hệt như cũ
            var prunedRoot = success.Root is { } treeRoot ? PruneTriedTree(treeRoot, request) : null;
            if (remaining.Count == 0 || (success.Root is not null && prunedRoot is null))
            {
                if (!queue.TryRemove(request.Id, out _))
                    return true; // vừa bị cancel/abort gỡ — bên kia đã báo outcome rồi
                request.Completion.TrySetResult(request.Retry.HasTried
                    ? CompleteExhaustion(request)
                    : new DispatchOutcome.Error(503,
                        $"The model '{request.Model}' is temporarily unavailable",
                        "server_error", null, null));
                return true;
            }

            candidate = await selector.TrySelectAsync(
                new SelectionSuccess(remaining, success.Mode, success.ComboName, prunedRoot), ct);
            if (candidate is null)
                return false; // park — item KHÔNG bị Take, chờ Changed|Exited

            var enter = await executions.TryEnterAsync(candidate.Provider.Id, request.Id,
                candidate.Provider.Name, candidate.Model.ModelId, request.Priority,
                request.EnqueuedAt, TriedAccountsOf(candidate, request.Retry), ct);
            if (enter is TryEnterResult.Entered entered)
            {
                accountId = entered.AccountId;
                break;
            }
            if (enter is TryEnterResult.Full)
                return false; // capacity hết → park, Exited/Changed đánh thức

            // NoAccountLeft: mọi TK enabled của provider này đã thử nhưng snapshot còn ghi
            // chưa (stale) — đánh dấu pair để filter loại, rồi chọn lại (hữu hạn)
            request.Retry.MarkTried(candidate.Provider.Id, candidate.Model.ModelId);
        }

        if (!queue.Take(request.Id, out var taken))
        {
            // Take fail = item vừa bị huỷ/abort giữa TryEnter và Take — trả slot ngay (giữ hành vi 3B)
            executions.Exit(request.Id);
            return true;
        }

        // H2: publish TRƯỚC khi fire ServeAsync để sequence luôn là
        // DispatchStarted → Attempt (Route còn null — chưa chọn xong attempt, spec trace §4)
        trace.Publish(new TraceEvent(request.Id, TraceStage.DispatchStarted, request.Model,
            null, null, null, null, null, DateTimeOffset.Now, success.Mode.ToString()));

        _ = ServeAsync(taken, candidate, remaining, success.Mode, accountId, success.ComboName,
            success.Root);
        return true;
    }

    /// <summary>
    /// Serve 1 request qua vòng walk exhaustive (spec exhaustive-failover §2.4/§3.2): mỗi attempt
    /// fail ghi journal rồi rẽ theo cấp — Account (Retryable 429/408/5xx + Fatal 401/403) →
    /// <c>MarkAccountTried</c> + <c>TryEnter</c> TK kế cùng provider; Model/Provider → đánh dấu
    /// rồi candidate-advance; hết list → <see cref="CompleteExhaustion"/> (Passthrough/Error502).
    /// Fire-and-forget từ <see cref="TryDispatchOnceAsync"/> — không block dispatcher loop.
    /// </summary>
    private async Task ServeAsync(ProxyRequest request, ModelCandidate candidate,
        IReadOnlyList<ModelCandidate> remaining, ComboMode mode, long accountId, string? comboName,
        SelectionNode? root)
    {
        // Ước lượng N cho log "attempt k/N" (spec §5): Attempts đã có khi vào serve + tổng TK
        // enabled của snapshot remaining lúc này — chỉ phục vụ log, có thể lệch nhẹ khi park
        // rồi dispatch lại (snapshot mới khi vào ServeAsync lần sau).
        var attemptBudget = request.Retry.Attempts
            + remaining.Sum(r => r.Provider.Accounts?.Count(a => a.Enabled) ?? 0);

        // Scope pick cho request này: ProxyHealthHandler (async frame con) ghi exit vừa dùng vào
        // holder tạo ở đây — dispatcher đọc ProxyContext.LastPick sau attempt để chặn exit khi
        // IP-abuse 403 (write AsyncLocal ở frame con không nổi lên frame này).
        ProxyContext.BeginPickScope();

        // Complete exhaustion tập trung — 3 điểm gọi (advance đầu, prune trong loop, NoAccountLeft)
        // dùng chung: mô tả attempt VỪA fail (candidate/account current qua closure), log TRƯỚC
        // khi complete outcome (I2). Exit đã làm ở nhánh xử lý lỗi trước khi rơi xuống đây.
        void CompleteExhausted()
        {
            LogAttemptFail(request, candidate, accountId, attemptBudget, "exhausted");
            request.Completion.TrySetResult(CompleteExhaustion(request));
        }

        while (true)
        {
            DispatchOutcome outcome;
            // attemptNo/attemptRoute khai báo NGOÀI try để H3b (sau RecordAttempt, cùng ngoài try)
            // dùng lại đúng attempt vừa chạy — attemptNo = Attempts đã journal + 1, không nhầm index
            var attemptNo = request.Retry.Attempts + 1;
            var attemptRoute = new TraceRoute(comboName, candidate.Provider.Name,
                AccountNameOf(candidate, accountId),
                // ComboPath từ cây ĐÃ prune theo RetryState — candidate vừa được chọn từ cây
                // prune nên luôn tìm thấy path; diamond nhiều match → path đầu tiên (đủ tên+mode).
                // Pruned null (phòng drift prune/FilterRemaining) → ComboPath null, không NRE.
                root is null
                    ? null
                    : ComboPathOf(PruneTriedTree(root, request), candidate),
                // Model LÁ thật attempt này gửi upstream — direct/pin (root null) cũng mang,
                // không suy diễn từ alias (spec 005 D2)
                candidate.Model.ModelId);
            // H3a: publish attempt start ngay trước lần gửi upstream, với route đủ combo/provider/
            // account — UI vẽ circle vào nhánh ngay khi attempt đang chạy (spec trace §4).
            // Đặt NGOÀI try: các catch bên dưới chỉ dành cho ForwardAsync — publish không đổi behavior.
            trace.Publish(new TraceEvent(request.Id, TraceStage.Attempt, request.Model, attemptRoute,
                attemptNo, null, null, null, DateTimeOffset.Now, null, AttemptDone: false));
            try
            {
                // First dispatch commit phải trước upstream side effect; park/retry sau không reset history.
                request.MarkDispatched();
                // RequestAborted của client — disconnect giữa chừng cắt stream, không phải lỗi upstream (3A)
                outcome = await handler.ForwardAsync(request.Context, candidate.Provider,
                    candidate.Model, request.Body, accountId,
                    ProxyProtocols.For(request.Endpoint), request.Context.RequestAborted);
            }
            catch (OperationCanceledException) when (request.Context.RequestAborted.IsCancellationRequested)
            {
                outcome = new DispatchOutcome.Aborted(); // client ngắt giữa serve — không 502 (3A parity)
            }
            catch (Exception ex)
            {
                // Response đã commit (stream giữa chừng) → Aborted: endpoint KHÔNG append JSON 500 vào stream (I1).
                // Log bọc INLINE: nếu ném, outcome sẽ không bao giờ ghi → endpoint treo vĩnh viễn (I2)
                try
                {
                    // Ghi kèm RequestId/ProviderKey/ModelKey + stack (Details) — dòng "Lỗi dispatcher"
                    // không correlation thì không truy được request/provider nào chết
                    log.Write(new LogEntry
                    {
                        Severity = LogSeverity.Error,
                        Category = LogCategory.Request,
                        // attempt/TK/kết luận: dispatcher là nơi DUY NHẤT biết attempt nào và client nhận gì
                        // (handler không thấy attempt; endpoint không thấy exception) — spec §4.2
                        Message = $"Lỗi dispatcher: {ex.Message} — attempt #{attemptNo}, "
                                  + $"account '{AccountNameOf(candidate, accountId)}', "
                                  + $"{(request.Context.Response.HasStarted ? "stream đã gửi → Aborted" : "chưa gửi gì → 500")}.",
                        Details = ex.ToString() + StreamDeathHint(ex),
                        ErrorCode = ex.GetType().Name,
                        RequestId = request.Id,
                        ProviderKey = candidate.Provider.Name,
                        ModelKey = candidate.Model.ModelId,
                    });
                }
                catch
                {
                    // Nuốt chủ đích: "log không được làm hỏng request path"
                }
                outcome = request.Context.Response.HasStarted
                    ? new DispatchOutcome.Aborted
                    {
                        TerminalWaitTimedOut = ex is UpstreamTerminalTimeoutException,
                    }
                    : new DispatchOutcome.Error(500, "Internal server error", "server_error", null, null);
            }

            // IP-abuse 403 (spec opencode-free-gate-v2 §7.3): egress bị upstream chặn — account
            // và shape request không liên quan nên KHÔNG xoay account/model. Chặn exit vừa dùng
            // rồi thử LẠI cùng route; pool tự bỏ qua exit đã block nên lần sau đi exit kế.
            if (outcome is DispatchOutcome.Blocked blocked)
            {
                var pick = ProxyContext.LastPick;
                if (pick is not null)
                {
                    pool.ReportBlocked(pick.Id, ProxyPool.BlockedTtl);
                    if (request.Retry.BlockedRetries < MaxBlockedRetries)
                    {
                        request.Retry.BlockedRetries++;
                        continue; // cùng route, cùng slot — attempt kế trên exit khác
                    }
                }

                // Direct egress (không có exit nào) hoặc đã kiệt lượt đổi exit: mở gate
                // toàn-provider để request sau fail nhanh, rồi trả nguyên 403 cho client.
                NoteNetworkBlocked(candidate, blocked);
                executions.Exit(request.Id);
                request.Completion.TrySetResult(blocked);
                return;
            }

            if (outcome is not (DispatchOutcome.Retryable or DispatchOutcome.Fatal))
            {
                // Không phải Retryable/Fatal: trả slot rồi complete (Handled/Passthrough/Error/Cancelled/Aborted)
                // Spec transient-retry §6.1: attempt thành công sau retry là attempt thật (Attempts=2);
                // record CHỈ khi đã retry — journaling exhaustive-failover cho request thường giữ nguyên (§3.4)
                if (outcome is DispatchOutcome.Handled && request.Retry.TransientRetries > 0)
                {
                    request.Retry.RecordAttempt(candidate.Provider.Name, candidate.Model.ModelId,
                        AccountNameOf(candidate, accountId), 200);
                    // H3b parity cho attempt thành công sau retry: publish cặp (start, done) như
                    // nhánh lỗi — thiếu done thì UI treo circle "đang chạy" cho attempt đã xong (§6.2)
                    trace.Publish(new TraceEvent(request.Id, TraceStage.Attempt, request.Model,
                        attemptRoute, attemptNo, 200, null, null, DateTimeOffset.Now, null,
                        AttemptDone: true));
                }
                executions.Exit(request.Id);
                request.Completion.TrySetResult(outcome);
                return;
            }

            var status = outcome switch
            {
                DispatchOutcome.Retryable r => r.Status,
                DispatchOutcome.Fatal f => f.Status,
                _ => null,
            };
            // Journal attempt (spec exhaustive-failover §2.4) — Warn attempt fail (§5) và
            // Details JSON trail của log exhaustion đọc từ Attempts/Trail;
            // accountName tra từ snapshot theo accountId, không có (sentinel 0/TK xóa) → "-"
            request.Retry.RecordAttempt(candidate.Provider.Name, candidate.Model.ModelId,
                AccountNameOf(candidate, accountId), status);
            // H3b: parity RetryState — status null = lỗi mạng (outcome không có HTTP status),
            // có status = lỗi HTTP → UI phân loại FailureKind "network"/"http"
            trace.Publish(new TraceEvent(request.Id, TraceStage.Attempt, request.Model, attemptRoute,
                attemptNo, status, null, status is null ? "network" : "http", DateTimeOffset.Now,
                null, AttemptDone: true));
            // LastFailure nhận từ CẢ 2 outcome — attempt cuối quyết định exhaustion (spec exhaustive-failover §2.3)
            request.Retry.LastFailure = outcome switch
            {
                DispatchOutcome.Retryable r =>
                    new RetryState.Failure(r.Status, r.ContentType, r.Body, r.RetryAfter),
                DispatchOutcome.Fatal f =>
                    new RetryState.Failure(f.Status, f.ContentType, f.Body, f.RetryAfter),
                _ => request.Retry.LastFailure,
            };

            // Retry transient cùng (provider, model, account) trước khi failover (spec transient-retry §3.2).
            // Lỗi mạng không đi qua Retryable: handler catch 3A trả Fatal(Provider, Status=null) —
            // spec §3.1 coi null là transient nên phải bắt cả 2 shape tại đây (404-khác có Status thật → không khớp)
            if (IsTransientOutcome(outcome)
                && request.Retry.TransientRetries < settings.TransientMaxRetries)
            {
                request.Retry.TransientRetries++;
                var wait = BackoffPolicy.Delay(request.Retry.TransientRetries, settings.TransientBackoffBaseMs);
                LogAttemptFail(request, candidate, accountId, attemptBudget,
                    $"chờ {wait.TotalMilliseconds:0}ms retry ({request.Retry.TransientRetries}/{settings.TransientMaxRetries})",
                    LogSeverity.Info);
                try
                {
                    await Task.Delay(wait, request.Context.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                    // Client abort trong delay — mirror nhánh abort hiện có: trả slot, báo Aborted
                    executions.Exit(request.Id);
                    request.Completion.TrySetResult(new DispatchOutcome.Aborted());
                    return;
                }
                continue; // vòng serve — publish Attempt start mới (attemptNo++), CÙNG route
            }

            // Retryable (429/408/5xx) dispatcher gán cấp Account (spec exhaustive-failover §3.1);
            // riêng quota free-tier của OpenCode (FreeUsageLimitError) là cap toàn provider —
            // xoay TK cùng provider vô ích, nâng thẳng lên cấp Provider để bỏ mọi candidate cùng provider.
            var level = outcome switch
            {
                DispatchOutcome.Fatal fatal => fatal.Level,
                DispatchOutcome.Retryable retryable when IsProviderWideQuotaFailure(retryable) =>
                    FailoverLevel.Provider,
                _ => FailoverLevel.Account,
            };
            // Cùng lỗi này còn mở gate SỐNG QUA REQUEST (ProviderQuotaGate) — nếu chỉ MarkProviderFailed
            // thì request kế trong cùng burst vẫn gọi upstream rồi ăn lại đúng 429 đó.
            if (outcome is DispatchOutcome.Retryable quotaRetryable)
                NoteGlobalQuota(candidate, quotaRetryable);

            if (level == FailoverLevel.Account)
            {
                request.Retry.MarkAccountTried(candidate.Provider.Id, accountId);
                // Exit TRƯỚC TryEnter — trả slot TK cũ, TK kế reserve lại trong cùng request (§2.4)
                executions.Exit(request.Id);
                TryEnterResult enter;
                try
                {
                    enter = await executions.TryEnterAsync(candidate.Provider.Id, request.Id,
                        candidate.Provider.Name, candidate.Model.ModelId, request.Priority,
                        request.EnqueuedAt, TriedAccountsOf(candidate, request.Retry),
                        request.Context.RequestAborted);
                }
                catch (OperationCanceledException) when (request.Context.RequestAborted.IsCancellationRequested)
                {
                    // Slot đã trả — chỉ cần báo outcome (idempotent TCS)
                    request.Completion.TrySetResult(new DispatchOutcome.Aborted());
                    return;
                }
                catch (Exception ex)
                {
                    // Slot đã trả — lỗi enter phải thành outcome, không được nuốt (I2)
                    request.Completion.TrySetResult(AdvanceFailureOutcome(request, ex));
                    return;
                }

                switch (enter)
                {
                    case TryEnterResult.Entered entered:
                        // Warn TRƯỚC khi đổi accountId — mô tả TK VỪA fail (spec §5)
                        LogAttemptFail(request, candidate, accountId, attemptBudget,
                            "chuyển TK kế");
                        accountId = entered.AccountId; // cùng candidate — tiếp vòng serve với TK kế
                        continue;
                    case TryEnterResult.Full:
                        // TK chưa thử còn đó nhưng đầy → park chờ Exited; KHÔNG MarkTried pair
                        LogAttemptFail(request, candidate, accountId, attemptBudget, "chờ slot");
                        ReenqueueForPark(request);
                        return;
                    default: // NoAccountLeft — mọi TK enabled của provider này đã thử
                        // Warn hoãn đến khi biết action ở candidate-advance (chuyển * kế / exhausted)
                        request.Retry.MarkTried(candidate.Provider.Id, candidate.Model.ModelId);
                        break; // rơi xuống candidate-advance
                }
            }
            else
            {
                if (level == FailoverLevel.Provider)
                {
                    // Lỗi provider-wide (mạng/404 khác) — filter loại MỌI candidate của provider,
                    // kể cả model chưa thử (§2.3): dispatch lại không tốn timeout thử model khác
                    request.Retry.MarkProviderFailed(candidate.Provider.Id);
                }
                request.Retry.MarkTried(candidate.Provider.Id, candidate.Model.ModelId);
                executions.Exit(request.Id);
            }

            // — Candidate-advance (spec exhaustive-failover §2.4) —
            var next = FilterRemaining(remaining, request);
            var nextRoot = root is { } treeRoot ? PruneTriedTree(treeRoot, request) : null;
            if (next.Count == 0 || (root is not null && nextRoot is null))
            {
                CompleteExhausted();
                return;
            }

            // Vòng trong: candidate kế trả NoAccountLeft (snapshot stale) → MarkTried(pair) →
            // lọc lại; mỗi vòng 1 pair nên hữu hạn, không loop vô hạn
            while (true)
            {
                ModelCandidate? nextCandidate;
                long? nextAccountId = null;
                try
                {
                    // Prune lại mỗi vòng — MarkTried(pair) vòng trước gỡ lá khỏi cây (composition)
                    nextRoot = root is { } rt ? PruneTriedTree(rt, request) : null;
                    if (root is not null && nextRoot is null)
                    {
                        CompleteExhausted();
                        return;
                    }
                    nextCandidate = await selector.TrySelectAsync(
                        new SelectionSuccess(next, mode, comboName, nextRoot),
                        request.Context.RequestAborted);
                    if (nextCandidate is not null)
                    {
                        var enter = await executions.TryEnterAsync(nextCandidate.Provider.Id,
                            request.Id, nextCandidate.Provider.Name, nextCandidate.Model.ModelId,
                            request.Priority, request.EnqueuedAt,
                            TriedAccountsOf(nextCandidate, request.Retry),
                            request.Context.RequestAborted);
                        switch (enter)
                        {
                            case TryEnterResult.Entered entered:
                                nextAccountId = entered.AccountId;
                                break;
                            case TryEnterResult.Full:
                                nextCandidate = null; // capacity corner — park (khối dưới)
                                break;
                            default: // NoAccountLeft — đánh dấu pair rồi lọc lại (hữu hạn)
                                request.Retry.MarkTried(nextCandidate.Provider.Id,
                                    nextCandidate.Model.ModelId);
                                next = FilterRemaining(next, request);
                                if (next.Count == 0)
                                {
                                    CompleteExhausted();
                                    return;
                                }
                                continue; // vòng trong — chọn candidate khác
                        }
                    }
                }
                catch (OperationCanceledException) when (request.Context.RequestAborted.IsCancellationRequested)
                {
                    // Exit đã xong trước advance — chỉ cần báo outcome (idempotent TCS)
                    request.Completion.TrySetResult(new DispatchOutcome.Aborted());
                    return;
                }
                catch (Exception ex)
                {
                    // Slot đã trả — lỗi select/enter phải thành outcome, không được nuốt (I2)
                    request.Completion.TrySetResult(AdvanceFailureOutcome(request, ex));
                    return;
                }

                if (nextCandidate is null)
                {
                    // Selector null (mọi candidate kẹt capacity) hoặc TryEnter Full — park lại,
                    // TK đã trả qua Exit
                    LogAttemptFail(request, candidate, accountId, attemptBudget, "chờ slot");
                    ReenqueueForPark(request);
                    return;
                }

                // Action theo nhánh rẽ thực đi (spec §5): cùng provider → đổi candidate,
                // khác provider (kể cả fail cấp Provider) → chuyển provider kế
                LogAttemptFail(request, candidate, accountId, attemptBudget,
                    nextCandidate.Provider.Id == candidate.Provider.Id
                        ? "chuyển candidate kế"
                        : "chuyển provider kế");
                candidate = nextCandidate;
                remaining = next;
                accountId = nextAccountId!.Value; // Entered ⇒ nextAccountId gán (TK mới mỗi vòng — D-B6)
                break; // ra vòng ngoài — forward attempt kế
            }
        }
    }

    /// <summary>
    /// Lỗi exception giữa select/enter sau khi slot đã trả — log Error (bọc nuốt I2) rồi trả
    /// outcome: response đã stream → <see cref="DispatchOutcome.Aborted"/>, chưa → Error 500.
    /// </summary>
    private DispatchOutcome AdvanceFailureOutcome(ProxyRequest request, Exception ex)
    {
        try
        {
            // Ghi kèm RequestId + stack để truy được request nào chết (nơi này chưa có candidate scope)
            log.Write(new LogEntry
            {
                Severity = LogSeverity.Error,
                Category = LogCategory.Request,
                Message = $"Lỗi dispatcher: {ex.Message}",
                Details = ex.ToString(),
                ErrorCode = ex.GetType().Name,
                RequestId = request.Id,
            });
        }
        catch
        {
            // Nuốt chủ đích: "log không được làm hỏng request path"
        }
        return request.Context.Response.HasStarted
            ? new DispatchOutcome.Aborted()
            : new DispatchOutcome.Error(500, "Internal server error", "server_error", null, null);
    }

    /// <summary>Payload lỗi resolve — GIỮ NGUYÊN message/type/param/code 3A, chỉ đổi nơi gọi (spec §4).</summary>
    private static DispatchOutcome.Error CreateResolveError(SelectionFailure failure) =>
        failure.Reason == ResolveFailure.NotFound
            ? new(404, $"The model '{failure.ModelId}' does not exist",
                "invalid_request_error", "model", "model_not_found")
            : new(503, $"The model '{failure.ModelId}' is not supported yet",
                "server_error", null, null);

    private void LogResolveFailure(SelectionFailure failure)
    {
        if (failure.Reason == ResolveFailure.NotFound)
            log.Warn($"Model '{failure.ModelId}' không tồn tại hoặc đã tắt.", LogCategory.Request);
        else
            log.Warn($"Model '{failure.ModelId}' thuộc provider Anthropic — chưa hỗ trợ (3E).",
                LogCategory.Request);
    }

    /// <summary>
    /// Candidate chưa thử trong request này + chưa fail cấp Provider + còn TK enabled chưa thử
    /// — dùng cho dispatch đầu và mỗi bước walk (spec exhaustive-failover §3.2).
    /// </summary>
    private IReadOnlyList<ModelCandidate> FilterRemaining(IReadOnlyList<ModelCandidate> candidates,
        ProxyRequest request) =>
        candidates
            .Where(c => !request.Retry.IsTried(c.Provider.Id, c.Model.ModelId)
                && !request.Retry.IsProviderFailed(c.Provider.Id)
                && HasEnabledUntriedAccount(c, request.Retry))
            .ToList();

    /// <summary>
    /// Còn TK enabled CHƯA thử (spec exhaustive-failover §3.2): nav Accounts chưa load (null)
    /// → không loại ở đây — ExecutionList tự filter sau materialize; mọi TK disabled hoặc đã
    /// thử trong request này → loại candidate (giữ lại thì TryEnter tạo sentinel 0 forward 503
    /// thay vì chọn TK healthy).
    /// </summary>
    private static bool HasEnabledUntriedAccount(ModelCandidate candidate, RetryState retry) =>
        candidate.Provider.Accounts?
            .Any(a => a.Enabled && !retry.IsAccountTried(candidate.Provider.Id, a.Id)) != false;

    /// <summary>
    /// Prune cây selection theo <paramref name="request"/>.Retry (composition, plan Task 5):
    /// lá đã thử (pair tried / provider failed / hết TK untried) bị gỡ; unit rỗng sau prune
    /// → <see langword="null"/> (subtree exhausted). Criteria GIỐNG <see cref="FilterRemaining"/>
    /// — flat <c>remaining</c> và cây prune phải nhất quán, không được lệch (selector tree-walk
    /// trả lá đã tried = infinite loop). Điều kiện exhaustion trong walk có thêm nhánh
    /// <c>prunedRoot == null</c> là defense-in-depth: nếu 2 criteria bao giờ lệch thì cây
    /// thắng (nguồn tree-path), không treo. <paramref name="node"/> root = <see langword="null"/>
    /// (flat path) không gọi tới đây.
    /// </summary>
    private static SelectionNode? PruneTriedTree(SelectionNode node, ProxyRequest request)
    {
        switch (node)
        {
            case CandidateLeaf leaf:
                var c = leaf.Candidate;
                return !request.Retry.IsTried(c.Provider.Id, c.Model.ModelId)
                    && !request.Retry.IsProviderFailed(c.Provider.Id)
                    && HasEnabledUntriedAccount(c, request.Retry)
                    ? leaf
                    : null;
            case ComboUnit unit:
                List<SelectionNode> prunedChildren = [];
                foreach (var child in unit.Children)
                {
                    if (PruneTriedTree(child, request) is { } kept)
                        prunedChildren.Add(kept);
                }
                // Unit không còn lá = không thể serve — gỡ khỏi cây (FB cha sẽ nhảy item kế)
                return prunedChildren.Count == 0
                    ? null
                    : unit with { Children = prunedChildren };
            default:
                return null;
        }
    }

    /// <summary>
    /// DFS cây đã prune tìm leaf = <paramref name="target"/> (ProviderId + ModelId) — trả danh
    /// sách hop root→leaf, KHÔNG gồm leaf (leaf đã có trong Route.Provider). Diamond nhiều
    /// match → trả path đầu tiên. Cây null (prune rỗng / drift phòng hờ) → <see langword="null"/>.
    /// </summary>
    private static IReadOnlyList<TraceHop>? ComboPathOf(SelectionNode? root, ModelCandidate target)
    {
        if (root is null)
            return null;
        List<TraceHop> path = [];
        return TryFindComboPath(root, target, path) ? path : null;
    }

    private static bool TryFindComboPath(SelectionNode node, ModelCandidate target,
        List<TraceHop> path)
    {
        switch (node)
        {
            case CandidateLeaf leaf:
                return leaf.Candidate.Provider.Id == target.Provider.Id
                    && leaf.Candidate.Model.ModelId == target.Model.ModelId;
            case ComboUnit unit:
                path.Add(new TraceHop(unit.Name, unit.Mode));
                foreach (var child in unit.Children)
                {
                    if (TryFindComboPath(child, target, path))
                        return true;
                }
                path.RemoveAt(path.Count - 1); // backtrack — nhánh này không chứa target
                return false;
            default:
                return false;
        }
    }

    /// <summary>
    /// 429 hết quota cap theo provider — không xoay account/model cùng provider được:
    /// shape cũ <c>error.type=FreeUsageLimitError</c> (OpenCode Zen free tier — probe 26/10:
    /// key hợp lệ/key sai/không key đều cùng 429), hoặc shape v2 của backlog E2
    /// (<c>AI_APICallError</c> + <c>Invalid credential</c>, issue #54338 — hết quota mà
    /// thường không kèm <c>Retry-After</c>; gate vẫn nghe Retry-After khi upstream có).
    /// </summary>
    private static bool IsProviderWideQuotaFailure(DispatchOutcome.Retryable retryable) =>
        retryable.Status == 429
        && (retryable.Body.AsSpan().IndexOf("FreeUsageLimitError"u8) >= 0
            || (retryable.Body.AsSpan().IndexOf("AI_APICallError"u8) >= 0
                && retryable.Body.AsSpan().IndexOf("Invalid credential"u8) >= 0));

    /// <summary>
    /// Egress hiện tại bị OpenCode chặn (IP-abuse 403) và không còn exit để đổi — mở gate
    /// toàn-provider 15m (<see cref="ProxyPool.BlockedTtl"/>, constant theo spec §7.3: chưa
    /// setting hóa) rồi log Warning để người dùng biết phải đổi egress/proxy hoặc chờ.
    /// Request sau trong window replay nguyên body 403 này (ApplyQuotaBlocks).
    /// </summary>
    /// <param name="candidate">Candidate vừa fail (nguồn tên/id provider).</param>
    /// <param name="blocked">Outcome Blocked — status/body để replay cho request sau.</param>
    private void NoteNetworkBlocked(ModelCandidate candidate, DispatchOutcome.Blocked blocked)
    {
        quotaGate.Report(candidate.Provider.Id,
            new RetryState.Failure(blocked.Status, blocked.ContentType, blocked.Body,
                ProxyPool.BlockedTtl),
            ProxyPool.BlockedTtl);
        try
        {
            log.Write(new LogEntry
            {
                Severity = LogSeverity.Warning,
                Category = LogCategory.Request,
                Message =
                    $"OpenCode chặn egress hiện tại (IP-abuse 403) — provider '{candidate.Provider.Name}' " +
                    $"tạm bỏ {(int)ProxyPool.BlockedTtl.TotalMinutes} phút; đổi egress/proxy hoặc chờ hết hạn.",
                Details = ErrorSnippet(new RetryState.Failure(
                    blocked.Status, blocked.ContentType, blocked.Body, ProxyPool.BlockedTtl)),
                ProviderId = candidate.Provider.Id,
            });
        }
        catch
        {
            // Nuốt chủ đích: log không được làm hỏng request path
        }
    }

    /// <summary>
    /// Attempt 429 cap-toàn-cục → mở gate cho provider (kèm log Warning CHỈ ở transition mở
    /// window, burst hàng chục request không được dày đặc log). Không phải mọi 429: chỉ shape
    /// <see cref="IsProviderWideQuotaFailure"/> — 429 thường vẫn xoay TK như cũ.
    /// </summary>
    /// <param name="candidate">Candidate vừa fail (nguồn tên provider, không phải id suông).</param>
    /// <param name="failure">Outcome retryable — status/body/Retry-After để request sau replay.</param>
    private void NoteGlobalQuota(ModelCandidate candidate, DispatchOutcome.Retryable failure)
    {
        if (!IsProviderWideQuotaFailure(failure))
            return;

        // TTL đọc tại thời điểm mở window (user có thể đổi setting giữa burst).
        var fallback = TimeSpan.FromSeconds(Math.Clamp(settings.ProviderQuotaBlockSec, 0, 3600));
        var providerId = candidate.Provider.Id;
        var wasBlocked = quotaGate.TryGetBlock(providerId, out _);
        quotaGate.Report(providerId,
            new RetryState.Failure(failure.Status, failure.ContentType, failure.Body, failure.RetryAfter),
            fallback);
        if (wasBlocked || !quotaGate.TryGetBlock(providerId, out var block))
            return; // window đã mở trước đó (hoặc vừa tắt bằng setting 0) — không log lại

        try
        {
            log.Write(new LogEntry
            {
                Severity = LogSeverity.Warning,
                Category = LogCategory.Request,
                Message =
                    $"Provider '{candidate.Provider.Name}' cạn quota toàn cục — bỏ qua mọi tài khoản " +
                    $"{(int)Math.Ceiling(block!.RetryAfter!.Value.TotalSeconds)}s (không xoay tài khoản nữa)",
                Details = ErrorSnippet(new RetryState.Failure(
                    failure.Status, failure.ContentType, failure.Body, failure.RetryAfter)),
                ProviderId = candidate.Provider.Id,
            });
        }
        catch
        {
            // Nuốt chủ đích: log không được làm hỏng request path
        }
    }

    /// <summary>
    /// Request mới: provider đang trong window quota bị coi như đã fail cấp Provider TRƯỚC cả
    /// khi chọn candidate — không gọi upstream, không xoay TK. Đánh dấu theo đúng convention
    /// <see cref="RetryState"/> (MarkProviderFailed + MarkTried ⇒ HasTried = true) để walk rỗng
    /// thành <see cref="CompleteExhaustion"/> (replay body 429 đã cache + Retry-After đếm ngược)
    /// thay vì 503 "temporarily unavailable".
    /// </summary>
    /// <param name="candidates">Candidate resolve được cho model của request.</param>
    /// <param name="request">Request sắp dispatch — RetryState bị đánh dấu theo gate.</param>
    private void ApplyQuotaBlocks(IReadOnlyList<ModelCandidate> candidates, ProxyRequest request)
    {
        foreach (var candidate in candidates)
        {
            if (!quotaGate.TryGetBlock(candidate.Provider.Id, out var block) || block is null)
                continue;

            // Failure đầu tiên thắng — ExhaustionOutcome chỉ replay một body cho client.
            request.Retry.LastFailure ??= block;
            request.Retry.MarkProviderFailed(candidate.Provider.Id);
            request.Retry.MarkTried(candidate.Provider.Id, candidate.Model.ModelId);

            try
            {
                log.Write(new LogEntry
                {
                    Severity = LogSeverity.Debug,
                    Category = LogCategory.Request,
                    Message =
                        $"Request {request.Id} bỏ qua provider '{candidate.Provider.Name}' — " +
                        $"window quota còn " +
                        $"{(int)Math.Ceiling(block.RetryAfter!.Value.TotalSeconds)}s, không gọi upstream",
                    RequestId = request.Id,
                    ProviderId = candidate.Provider.Id,
                });
            }
            catch
            {
                // Nuốt chủ đích: log không được làm hỏng request path
            }
        }
    }

    /// <summary>
    /// Lỗi transient có thể retry backoff cùng TK (spec transient-retry §3.1):
    /// <see cref="DispatchOutcome.Retryable"/> 408/5xx, hoặc lỗi mạng — handler catch 3A trả
    /// <see cref="DispatchOutcome.Fatal"/> cấp Provider với <c>Status=null</c> (không đi qua
    /// Retryable). 404-khác cũng là Fatal(Provider) nhưng có Status thật → không transient.
    /// </summary>
    private static bool IsTransientOutcome(DispatchOutcome outcome) => outcome switch
    {
        DispatchOutcome.Retryable rt => RetryClassifier.IsTransient(rt.Status),
        DispatchOutcome.Fatal { Level: FailoverLevel.Provider, Status: null } => true,
        _ => false,
    };

    /// <summary>
    /// Tên TK đã dùng cho journal attempt — tra từ snapshot theo <paramref name="accountId"/>;
    /// không có (sentinel 0 / TK bị xóa giữa chừng) → "-".
    /// </summary>
    private static string AccountNameOf(ModelCandidate candidate, long accountId) =>
        candidate.Provider.Accounts?.FirstOrDefault(a => a.Id == accountId)?.Name ?? "-";

    // Hint đọc-được-ngay cho người trực ca (spec §4.2/D2) — chỉ gắn cho 2 exception stream đã biết
    // để không nhiễu khi lỗi dispatcher là do resolver/DB.
    private static string StreamDeathHint(Exception ex) =>
        ex is UpstreamStreamDiedException or UpstreamIdleTimeoutException
            ? "\nChẩn đoán: upstream đóng/RST giữa stream (\"response ended prematurely\") — không "
              + "phải client cancel; đối chiếu dòng cùng RequestId ở handler (elapsed + route) "
              + "trước khi nghi proxy/hạ tầng."
            : "";

    /// <summary>
    /// Tập TK của provider <paramref name="candidate"/> đã thử trong request — truyền vào
    /// <c>TryEnter</c> làm exclude (spec exhaustive-failover §2.2): scope theo provider nên
    /// TK của provider khác không bị loại oan.
    /// </summary>
    private static IReadOnlySet<long> TriedAccountsOf(ModelCandidate candidate, RetryState retry)
    {
        HashSet<long> tried = [];
        if (candidate.Provider.Accounts is { } accounts)
        {
            foreach (var account in accounts)
            {
                if (retry.IsAccountTried(candidate.Provider.Id, account.Id))
                    tried.Add(account.Id);
            }
        }
        return tried;
    }

    /// <summary>Ghi log Error exhaustion rồi trả outcome — gọi 2 nơi (spec exhaustive-failover §4).</summary>
    private DispatchOutcome CompleteExhaustion(ProxyRequest request)
    {
        RecordExhaustion(request);
        return ExhaustionOutcome(request);
    }

    /// <summary>
    /// Log Error exhaustion (§5) — message nêu số attempt, Details = JSON mảng lịch sử
    /// attempt từ <see cref="RetryState.Trail"/> (khóa {p,m,a,s} — không body request, không
    /// API key). Bọc try: log ném không được chặn TrySetResult (I2).
    /// </summary>
    private void RecordExhaustion(ProxyRequest request)
    {
        try
        {
            log.Write(new LogEntry
            {
                Severity = LogSeverity.Error,
                Category = LogCategory.Request,
                Message = $"Request {request.Id} thất bại sau {request.Retry.Attempts} attempt — " +
                    "chuyển phản hồi cuối về client",
                Details = JsonSerializer.Serialize(request.Retry.Trail
                    .Select(r => new { p = r.Provider, m = r.Model, a = r.Account, s = r.Status })),
            });
        }
        catch
        {
            // Nuốt chủ đích: log không được phá outcome
        }
    }

    /// <summary>Exhaustion contract (spec exhaustive-failover §4): attempt cuối có HTTP → Passthrough nguyên; mạng → Error 502 (y như 3A).</summary>
    private static DispatchOutcome ExhaustionOutcome(ProxyRequest request)
    {
        var last = request.Retry.LastFailure;
        return last?.Status is { } status
            ? new DispatchOutcome.Passthrough(status, last.ContentType, last.Body,
                FormatRetryAfter(last.RetryAfter))
            : new DispatchOutcome.Error(502, "Upstream provider request failed", "server_error",
                null, null);
    }

    /// <summary>
    /// Ghi 1 dòng Warn cho attempt fail (spec §5.1): message nêu request, k/N (ước lượng),
    /// provider/model/account/status và action theo nhánh rẽ đã đi; Details = snippet lỗi
    /// upstream (≤500 ký tự) hoặc "lỗi mạng" — không body request, không API key.
    /// Bọc nuốt (I2): log không được chặn walk.
    /// </summary>
    /// <param name="request">Request đang serve — lấy id, <c>Attempts</c> (k) và <c>LastFailure</c>.</param>
    /// <param name="candidate">Candidate VỪA fail (trước khi advance).</param>
    /// <param name="accountId">TK VỪA fail (trước khi đổi sang TK/candidate kế).</param>
    /// <param name="attemptBudget">N ước lượng — snapshot tại đầu <c>ServeAsync</c>.</param>
    /// <param name="action">Action của nhánh rẽ: chuyển TK/provider/candidate kế, chờ slot, exhausted.</param>
    /// <param name="severity">Mức log — <see cref="LogSeverity.Info"/> cho dòng chờ retry transient,
    /// <see cref="LogSeverity.Warning"/> (mặc định) cho các caller fail khác.</param>
    private void LogAttemptFail(ProxyRequest request, ModelCandidate candidate, long accountId,
        int attemptBudget, string action, LogSeverity severity = LogSeverity.Warning)
    {
        var failure = request.Retry.LastFailure;
        var statusText = failure?.Status is { } code ? $"HTTP {code}" : "lỗi mạng";
        try
        {
            log.Write(new LogEntry
            {
                Severity = severity,
                Category = LogCategory.Request,
                Message =
                    $"Request {request.Id} — attempt {request.Retry.Attempts}/{attemptBudget} fail: " +
                    $"provider '{candidate.Provider.Name}'/'{candidate.Model.ModelId}' " +
                    $"account '{AccountNameOf(candidate, accountId)}' {statusText} → {action}",
                Details = ErrorSnippet(failure),
            });
        }
        catch
        {
            // Nuốt chủ đích: log không được chặn walk
        }
    }

    /// <summary>
    /// Snippet lỗi upstream cho <c>Details</c> log attempt (spec §5): body lỗi decode UTF-8,
    /// cắt 500 ký tự (best-effort); lỗi mạng (<see cref="RetryState.Failure.Status"/> null)
    /// → "lỗi mạng" — exception gốc đã có ở dòng Error của handler.
    /// </summary>
    private static string ErrorSnippet(RetryState.Failure? failure)
    {
        if (failure?.Status is null)
            return "lỗi mạng";
        try
        {
            var text = Encoding.UTF8.GetString(failure.Body);
            return text.Length <= 500 ? text : text[..500];
        }
        catch
        {
            // Decode lỗi (best-effort) — bỏ snippet, Warn message vẫn đầy đủ
            return string.Empty;
        }
    }

    /// <summary>
    /// Capacity corner (selector null / TryEnter Full): re-enqueue vào queue chờ <c>Exited</c>/<c>Changed</c>
    /// — KHÔNG phải requeue-vì-lỗi: candidate đã thử vẫn bị exclude qua <see cref="RetryState"/> (§3.2).
    /// </summary>
    private void ReenqueueForPark(ProxyRequest request)
    {
        if (request.Context.RequestAborted.IsCancellationRequested)
        {
            request.Completion.TrySetResult(new DispatchOutcome.Aborted());
            return;
        }
        request.MarkParked();
        if (!queue.Enqueue(request))
        {
            // Id đã có trong queue (rare) — không được nuốt im lặng, outcome luôn phải tới endpoint
            try
            {
                log.Error($"Không enqueue lại được request {request.Id} khi chờ slot.",
                    category: LogCategory.Request);
            }
            catch
            {
                // Nuốt chủ đích: log không được phá outcome
            }
            request.Completion.TrySetResult(new DispatchOutcome.Error(500, "Internal server error",
                "server_error", null, null));
            return;
        }
        // Token cancel giữa check trên và Enqueue: callback Register (endpoint) đã lỡ fire khi
        // item chưa trong queue → tự gỡ lại + Cancelled (giữ hành vi cancel 3B); TrySetResult idempotent.
        // Đọc một lần: publish bên dưới chỉ tin trạng thái tại thời điểm này.
        var canceled = request.Context.RequestAborted.IsCancellationRequested;
        if (canceled && queue.TryRemove(request.Id, out _))
        {
            request.Completion.TrySetResult(new DispatchOutcome.Cancelled());
        }
        // G1: marker park — chỉ publish khi request THẬT SỰ nằm trong queue chờ slot;
        // bị cancel ngay tại đây → không publish (request rời queue, endpoint publish Canceled —
        // tránh node non-terminal bị re-add sau terminal, spec §2.1);
        // Route/Attempt null để merge không ghi đè Route đã biết từ attempt trước (spec §2.5)
        if (!canceled)
        {
            trace.Publish(new TraceEvent(request.Id, TraceStage.Parked, request.Model,
                null, null, null, null, null, DateTimeOffset.Now));
        }
    }

    /// <summary>TimeSpan → chuỗi delta-seconds (InvariantCulture, ceiling) cho header Retry-After.</summary>
    private static string? FormatRetryAfter(TimeSpan? retryAfter) =>
        retryAfter is { } value
            ? ((int)Math.Ceiling(value.TotalSeconds))
                .ToString(CultureInfo.InvariantCulture)
            : null;
}
