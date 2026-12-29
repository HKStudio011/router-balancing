# Audit truth table — Request Observability (spec 005)

**Nhiệm vụ**: T001 — ma trận sự kiện lifecycle → Live Request Trace → API Monitor → badge (priority/headers), đánh dấu state giả/thiếu/mâu thuẫn, quyết định giữ/map/tách/bỏ. Đây là nguồn sự thật cho T006 (mapping trung tâm) và T007 (UI).

**Phạm vi đọc**: `ITraceFeed.cs`, `TraceFeed.cs`, `TraceNodeAggregator.cs`, `TraceNodeState.cs`, `ApiMonitorStore.cs`, `IApiMonitorStore.cs`, `DispatcherLoop.cs`, `ProxyApp.cs`, `RequestQueue.cs`, `RequestJournalWriter.cs`, `RequestCancelService.cs`, `KeeperLifecycle.cs`, `RequestTrace.razor`, `ApiMonitorPanel.razor`, `RequestDetailModal.razor`, `TraceColors.cs`, `MonitorFormat.cs`.

---

## 1. Điểm phát sự kiện (emit points)

| # | Sự kiện | Nơi phát | Dữ liệu event mang theo |
|---|---|---|---|
| E1 | `Received` (lần đầu) | `ProxyApp.RunQueueFirstAsync` (ProxyApp.cs:274), sau `monitor.StartRequest` | Model = **alias** client gửi, `Priority`, `Endpoint`, `ClientKeyId`; Route null |
| E1a | `Received` re-publish (G2) | ProxyApp.cs:327 — stream commit head 200 | Chỉ `HeadersSent: true` (stream-only); stage Received để không kéo node |
| E1b | `Received` re-publish (G3) | `RequestQueue.PublishPriorityUpdate` (RequestQueue.cs:201) khi Enqueue demote / SetPriority | Chỉ `Priority` mới; `ClientKeyId` null |
| E1c | `Received` restore | `QueueSnapshotRestorer` (QueueSnapshotRestorer.cs:138) | Restore queue snapshot sau update/restart |
| E2 | `DispatchStarted` | `DispatcherLoop.TryDispatchItemAsync` (DispatcherLoop.cs:210) — TRƯỚC khi fire ServeAsync | Mode; Route null; Model = alias |
| E3 | `Attempt` (start) | `DispatcherLoop.ServeAsync` (DispatcherLoop.cs:266) trước lần gửi upstream | `Route` (Combo/Provider/Account/**ComboPath**), `Attempt` số, `AttemptDone=false`; Model = **alias** |
| E3a | `Attempt` (done) | ServeAsync (352 attempt-thắng-sau-retry, 374 attempt-fail) | `AttemptDone=true`, `Status`, `FailureKind` "network"/"http" |
| E4 | `Parked` | `DispatcherLoop.ReenqueueForPark` (DispatcherLoop.cs:1036) — chỉ khi request thật sự nằm lại queue chờ slot | Route/Attempt **null** (merge không đè route cũ) |
| E5 | `Finished` (H4) | `ProxyApp.RunQueueFirstAsync` (ProxyApp.cs:372) qua `ClassifyOutcome` | Status, Success, `FailureKind "network"` khi stream chết mà client còn nối |
| E6 | `Canceled` (H4) | ProxyApp.cs:372 — outcome `Cancelled` hoặc `Aborted` | **KHÔNG mang nguồn cancel**; stream-death 0-byte + client còn nối bị override thành Finished+500 |
| E7 | Ring evict | Không có event — `TraceFeed` ring 200 + active-map remove khi terminal; `ApiMonitorStore` ring 50 drop oldest | — |

## 2. Ma trận sự kiện → 2 màn hình → badge

Trạng thái hiện tại (đọc code, chưa sửa):

| Sự kiện | Live Trace (RequestTrace + Aggregator + TraceColors) | API Monitor (ApiMonitorStore.OnPublished) | Badge | Đánh giá |
|---|---|---|---|---|
| E1 Received | Dot trắng, anchor **Queue**; node mới Stage=Received | Record skeleton **Queued** (merge ClientKeyId) | Priority nếu event mang Priority ≠ Normal | ✅ Nhất quán |
| E1a HeadersSent (G2) | Node giữ Stage, `HeadersSent=true` merge | **Bỏ qua** (Received → chỉ merge ClientKeyId) | Badge "headers" **chỉ khi** `node.HeadersSent == true` | ✅ Evidence-rule đúng (FR-004); cần test khóa |
| E1b Priority update (G3) | Node giữ Stage, Priority merge (không kéo dot về queue) | Bỏ qua | Badge theo Priority mới (High→blue, Highest→amber, Normal→ẩn) | ✅ Giữ; test khóa merge |
| E2 DispatchStarted | Dot xanh, anchor **Dispatch** — tính là "running" (`RunningCount`, glow) | State → **Running** | — | ✅ Hai màn hình đồng nghĩa |
| E3 Attempt start | Dot xanh, anchor **Attempt** chip account | State **Running**, route (Combo/Provider/Account) đè | — | ⚠️ **Thiếu**: Model = alias, **không có model thật** ở bất kỳ đâu |
| E3a Attempt done | Circle attempt đóng (AttemptDone) | Giữ Running, route đè | — | ✅ |
| E4 Parked | Dot trắng + **ring vàng** + badge "chờ slot", anchor **Queue**; KHÔNG tính running | **Giữ nguyên state cũ** (comment "marker Live Trace — monitor giữ nguyên") | Park badge ở queue row | ❌ **GIẢ (monitor)**: request từng DispatchStarted → Running, rồi park → monitor vẫn **Running** trong lúc đang chờ slot — vi phạm FR-003/SC-002 trên API Monitor. Live Trace ✅ đúng |
| E5 Finished | Dot xanh lá (success) / đỏ (fail), anchor Client, fade sau TTL | **Done** / **Error** | — | ✅ |
| E6 Canceled | Dot vàng, anchor Client | **Cancelled** | — | ⚠️ **Thiếu nguồn**: client disconnect, user/API cancel, system withdraw → **cùng một** Cancelled (lẫn Live Trace lẫn Monitor) — vi phạm FR-009/US3.2/US5 |
| E7 Ring evict | Node terminal tự fade rồi biến mất (Nodes chỉ giữ node còn hạn) | Record biến mất khỏi ring; `Store.Find` → null; modal fallback `record?.StartedAt` | — | ⚠️ Cần contract: **evict = không rõ**, không bao giờ hiển thị Running |

### Chênh lệch ngôn ngữ trạng thái giữa 2 màn hình

| Ngữ nghĩa | Live Trace | API Monitor | Ghi chú |
|---|---|---|---|
| Vừa nhận / trong queue | Received (dot trắng, Queue) | Queued | Đồng nghĩa ✅ |
| Đang chọn route / gửi upstream | DispatchStarted + Attempt (xanh, running) | Running | Đồng nghĩa ✅ |
| **Chờ slot sau khi từng dispatch** | Parked (Queue + ring vàng) — **đúng** | Running (treo) — **sai** | ❌ Khoảng trống chính — FR-003 |
| Thành công | Finished success (xanh lá) | Done | ✅ |
| Lỗi | Finished fail (đỏ) | Error | ✅ |
| Bị hủy | Canceled (vàng) | Cancelled | ⚠️ Thiếu nguồn cancel ở cả 2 |
| Kết thúc (không thành công) do upstream chết mid-stream | Finished đỏ + FailureKind "network" (0-byte: override 500) | Error | ✅ Đã phân biệt khỏi cancel qua outcome Error |

## 3. Cancel sources hiện có trong code (FR-009)

| Nguồn | Đường đi trong code | Outcome sản xuất | Hiện tại phân biệt được? |
|---|---|---|---|
| **Client disconnect — khi còn chờ queue** | `ctx.RequestAborted.Register` → `queue.TryRemove` (ProxyApp.cs:286-300; log "bị client ngắt khi đang chờ") | `DispatchOutcome.Cancelled` → H4 Canceled | ❌ Trùng hoàn toàn với user cancel (cùng outcome, không metadata) |
| **Client disconnect — khi đang serve** | `ServeAsync` catch `OperationCanceledException` khi `RequestAborted` (DispatcherLoop.cs:406, 443, 542; ReenqueueForPark:1002) | `DispatchOutcome.Aborted` → H4 Canceled (FailureKind null khi client thật sự biến mất) | ❌ Chỉ phân biệt được gián tiếp qua *không có* FailureKind |
| **User/API cancel — khi còn chờ** | `RequestCancelService.Cancel` (RequestCancelService.cs:16) — dùng chung cho HTTP `POST /v1/requests/{id}/cancel` (ProxyApp.cs:570) và nút Huỷ UI (RequestDetailModal → Proxy.CancelRequestAsync) | `DispatchOutcome.Cancelled` | ❌ Trùng client disconnect |
| **System cancel — shutdown/update (withdraw generation)** | `KeeperLifecycle.WithdrawPending` (KeeperLifecycle.cs:248) rút batch pending khi handoff generation mới | `DispatchOutcome.Cancelled` | ❌ Trùng 2 nguồn trên |
| **Upstream failure** | Không phải cancel: `AdvanceFailureOutcome`/`CompleteExhaustion` → `Passthrough`/`Error 502` → journal **Error**; stream chết mid-stream khi client còn nối → H4 Canceled + `FailureKind "network"` → journal **Error** | `Error` | ✅ Đã phân biệt qua outcome Error + ErrorCode network/http — giữ nguyên |

**Quyết định — có nên tách client-disconnect khỏi Cancelled không?**

- **TÁCH ở mức metadata, KHÔNG tách state.** Thêm enum `RequestCancelSource { Client, UserApi, System, Upstream }` (một enum dùng chung) mang trên:
  - `TraceEvent.CancelSource` (chỉ khác null ở event Canceled) — T004/T005 plumbing;
  - `ApiCallRecord.CancelSource` (append cuối record, default null) — monitor row hiển thị tag nguồn;
  - `LogEntry.CancelSource` (cột nullable) — request info/lịch sử sau restart.
- Lý do không thêm state mới kiểu `CancelledByClient`: (1) ApiCallState được serialize theo số giữa các generation (KeeperEventBus/MonitorSnapshot replay) — thêm member ở **cuối** enum an toàn, thêm giữa phải renumber; (2) `CancelledCount`/legend/màu dùng chung 5 state hiện tại vẫn đúng — nguồn cancel là thuộc tính của event terminal, không phải state riêng; (3) cả 2 màn hình đọc cùng 1 metadata → FR-006 nhất quán.
- Mapping outcome: Client/UserApi/System → journal `Cancelled`; Upstream → journal `Error` (giữ nguyên semantics ErrorRate hiện có). Monitor: state `Cancelled` + tag nguồn (Upstream hiển thị dưới Error + FailureKind network hiện có — không đổi state).
- Upstream nằm trong enum để truy vết được trường hợp hệ thống hủy request **do** lỗi upstream, dù ngày nay nó đi qua Error — không suy diễn ngược.

## 4. Quyết định giữ / map / tách / bỏ (cho T003–T008)

| # | Vấn đề | Quyết định | Contract cho T003–T008 |
|---|---|---|---|
| D1 | Monitor treo Running khi park (E4) | **MAP**: `Parked` → state mới `ApiCallState.Waiting` (append cuối enum, giữ nguyên số các member cũ — replay giữa generation không vỡ). Queued chỉ dành cho request chưa từng dispatch | `ApiCallState.Waiting = 5` |
| D2 | Model thật không tồn tại ở bất kỳ đâu | **THÊM**: `TraceRoute.ResolvedModel` (model lá attempt) — Attempt event là điểm phát; `LogEntry.ResolvedModelKey` (cột mới, null = không rõ). `ModelKey` giữ nguyên = alias (CHOT plan §1) | `TraceRoute(..., string? ResolvedModel = null)` (append cuối record); `LogEntry.ResolvedModelKey` |
| D3 | Cancel không phân biệt nguồn | **TÁCH bằng metadata** (§3): enum `RequestCancelSource` + `CancelSource` trên TraceEvent / ApiCallRecord / LogEntry. Không tách ApiCallState | `RequestCancelSource { Client, UserApi, System, Upstream }` |
| D4 | Journal không lưu combo → request info sau restart mất combo | **THÊM**: `LogEntry.ComboKey` (tên snapshot, rename-resilient như ProviderKey/ModelKey). Đường đi combo lồng (ComboPath) **chỉ live** (TraceRoute.ComboPath đã có) — dữ liệu lịch sử không bắt buộc backfill path | `LogEntry.ComboKey` |
| D5 | Account không có trong journal | **THÊM**: `LogEntry.AccountName` — **theo TÊN** (CHOT plan §2, rename-resilient; journal đã có pattern ProviderKey string-snapshot). TraceRoute.Account đã có tên | `LogEntry.AccountName` |
| D6 | Stats nhóm theo alias, không có chiều account | **MAP + THÊM**: `StatsSnapshot.ByModel` nhóm theo `ResolvedModelKey ?? "—"` (không suy diễn từ alias — FR-010); thêm `StatsSnapshot.ByAccount` nhóm theo `AccountName ?? "—"` | `StatsSnapshot.ByAccount` (append cuối record) |
| D7 | Request count khi failover | **GIỮ**: 1 request = 1 dòng terminal LogEntries (writer đã hoạt động đúng) — test khóa. Attempt là chiều riêng: TraceEvent ring + `RetryState.Trail` (in-memory), không vào stats | không thay đổi schema |
| D8 | Headers/priority badge | **GIỮ** cả 2 badge — đều có event nguồn thật (G2 stream-only, G3 queue-only). Priority Normal → ẩn; non-stream → không bao giờ có headers badge | không thay đổi schema; test khóa |
| D9 | Priority update giữa stream | **GIỮ merge rule hiện tại**: field-level merge, Received trên node tồn tại không kéo Stage. Pipeline chỉ phát G3 khi request còn trong queue (SetPriority NotUpdatable khi đang serve) — badge priority trên node serving = priority gốc, đúng sự thật | không thay đổi |
| D10 | Ring evict hiển thị | **THÊM mapping trung tâm**: `LifecycleMapping.MonitorState(ApiCallRecord?)` — record null (evict) → trả null; UI hiển thị "không rõ", **không bao giờ** Running (FR: edge case ring evict). Đây là hạt nhân của mapping trung tâm T006 — cả 2 panel + modal gọi 1 nguồn | `LifecycleMapping.MonitorState(TraceEvent)` + overload `MonitorState(ApiCallRecord?)` |
| D11 | Trạng thái mồ côi | **BỎ**: không có state giả nào khác phát hiện được ngoài D1 (Parked). `ApiCallState` 5 state + `Waiting` = đủ; không thêm `Dispatching` riêng cho DispatchStarted (2 màn hình đã đồng nghĩa) | — |

### Ghi chú phụ

- `Parked` KHÔNG publish khi request bị cancel ngay tại re-enqueue (DispatcherLoop.cs:1030-1038) — terminal duy nhất đến từ endpoint H4: nhất quán, giữ.
- `QueueSnapshotRestorer` phát Received khi restore — request restore vào queue phải hiển thị **Queued/Waiting** chứ không Running (monitor map Received → giữ state cũ; record restore mới → skeleton Queued) — test khóa qua D1 không đụng.
- Không log prompt/secret: các field mới (ResolvedModel, ComboKey, AccountName, CancelSource) đều là metadata định danh — không chạm FR-011.
- API Monitor row vẫn hiển thị `Model` = alias (như Live Trace model ban đầu); model thật là cột/chi tiết riêng sau khi T007 cập nhật UI — US1 yêu cầu hiện **cả hai**.

## 5. Ánh xạ sang task

| Task | Thực hiện theo |
|---|---|
| T003 | D2 (`LogEntry.ResolvedModelKey`), D4 (`ComboKey`), D5 (`AccountName`) + EF migration; writer capture từ Attempt Route |
| T004 | D2 (`TraceRoute.ResolvedModel`), D3 (`TraceEvent.CancelSource`); dispatcher publish model lá + nguồn cancel |
| T005 | D3 plumbing: RequestAborted → Client; RequestCancelService → UserApi; KeeperLifecycle.WithdrawPending → System; stream-death network → Upstream |
| T006 | D1 (`Waiting`), D10 (`LifecycleMapping` trung tâm), D11 |
| T007 | UI theo bảng §2 + D8/D9 badge, tag cancel source |
| T008 | D6 (`ByModel` resolved + `ByAccount`), D7 |
