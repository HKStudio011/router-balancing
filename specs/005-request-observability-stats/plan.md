# Implementation Plan: Request Observability và Statistics

**Branch**: `005-request-observability-stats` | **Date**: 2026-12-25 | **Spec**: [spec.md](spec.md)

## Summary

Làm cho trace/stats phản ánh đúng đường đi thực tế: model thật sau combo, waiting slot khác executing, cancel reason và account. Ưu tiên mở rộng dữ liệu đã có trong `TraceEvent`/`TraceRoute` và journal hiện có, tránh tạo hệ thống telemetry song song.

## Technical Context

**Language/Version**: C# / .NET 10; Blazor Razor.

**Primary Dependencies**: `ITraceFeed`, `TraceRoute`, `RequestJournalWriter`, `StatsService`, `ApiMonitorStore`, `RequestTrace.razor`, `ApiMonitorPanel.razor`, `RequestDetailModal.razor`.

**Storage**: SQLite `LogEntries` hiện có; có thể cần thêm snapshot account/model thật nếu projection hiện tại không đủ. `UsageDaily` đã có provider account nhưng chưa thay được request-level breakdown.

**Testing**: xUnit cho trace mapping, journal writer, stats và component/render helpers; integration test dispatcher với combo/failover.

**Target Platform**: Windows hiện tại; không giới hạn nền tảng vì thay đổi chủ yếu trong Core/UI.

**Constraints**: Không đổi routing semantics; không log secret/prompt; dữ liệu cũ không suy diễn; ring evict phải an toàn.

## Current findings

- `TraceEvent` đã có `Priority`, `HeadersSent`, `Route.Combo`, `Route.Provider`, `Route.Account`, `ComboPath`.
- `TraceStage` có `Received`, `DispatchStarted`, `Attempt`, `Finished`, `Canceled`, `Parked`; `ApiCallState` hiện có `Queued`, `Running`, `Done`, `Error`, `Cancelled`.
- `RequestJournalWriter.Pending` đã giữ Combo/Provider/Account, nhưng `LogEntry` hiện chỉ có `ProviderKey`/`ModelKey`; cần xác định account snapshot và model thật sẽ ghi ở đâu.
- `StatsService` đang aggregate từ `LogEntries`; cần mở dimensions mà không làm nhân đôi request count.

## Approach

1. **Audit truth table**: lập ma trận event → Live Trace state → API Monitor state → badge; quyết định trạng thái nào thật, nào cần bỏ/đổi tên.
2. **Model thật**: từ attempt/route hiện có, ghi model thật đã dispatch vào journal snapshot; request info hiển thị “combo → model thật”.
3. **Waiting vs executing**: map `Parked`/chưa có attempt đang chạy thành waiting; chỉ `Running`/attempt đang serve mới là executing.
4. **Headers/priority**: giữ badge nếu có event thật; thêm test chứng minh `HeadersSent` và priority update được render đúng, hoặc loại bỏ nhãn không có nguồn.
5. **Cancel reason**: mở rộng trace/outcome hiện có để phân biệt client disconnect, user/API cancel, system cancel; không ghi body.
6. **Stats dimensions**: thêm account snapshot và model thật vào projection/journal nếu cần migration nhỏ; aggregate theo request count và attempt count riêng biệt.
7. **UI**: cập nhật `RequestTrace`, `ApiMonitorPanel`, `RequestDetailModal` và localization từ cùng mapping trung tâm, tránh chuỗi switch trùng lặp.

## Files likely affected

```text
src/RouterBalancing.Core/Engine/ITraceFeed.cs
src/RouterBalancing.Core/Engine/ApiMonitorStore.cs
src/RouterBalancing.Core/Engine/IApiMonitorStore.cs
src/RouterBalancing.Core/Stats/RequestJournalWriter.cs
src/RouterBalancing.Core/Stats/StatsService.cs
src/RouterBalancing.Core/Domain/Entities/LogEntry.cs
src/RouterBalancing.Core/Storage/RouterBalancingDbContext.cs
src/RouterBalancing.Core/Storage/Migrations/  # nếu thêm snapshot columns
router-balancing/Components/Shared/RequestTrace.razor
router-balancing/Components/Shared/ApiMonitorPanel.razor
router-balancing/Components/Shared/RequestDetailModal.razor
router-balancing/Components/Shared/MonitorFormat.cs
router-balancing/vite-project/src/  # chỉ nếu cần class/style mới; chạy npm build và commit wwwroot/build đổi
```

## Phases

1. RED tests cho waiting slot, combo→model, cancel reason, API Monitor mapping và stats dimensions.
2. Mở rộng trace/journal snapshot; migration nếu cần.
3. Cập nhật mapping và UI.
4. Cập nhật stats query/breakdown.
5. Integration test combo/failover và dữ liệu cũ.
6. Full suite, review, convergence.

## Open questions - DA CHOT (nguoi dung duyet 2026-12-30)

1. **Model that ghi vao dau?** CHOT: them cot ResolvedModelKey moi (EF migration nho); ModelKey giu nguyen = model alias/yeu cau ban dau. US1 yeu cau hien ca hai.
2. **Account snapshot luu ten hay id?** CHOT: luu **ten snapshot** (rename-resilient) — nhat quan voi cach provider/model dang lam; id khong rename-safe.
3. **API Monitor states?** CHOT: audit truth table (Task 001) quyet dinh — uu tien mapping nhat quan tu 5 state hien co; chi tach state (vi du: client-disconnect khoi Cancelled) neu audit cho thieu.

## Risks

- Thêm column có thể cần migration và backfill không đủ dữ liệu.
- Stats có thể nhân đôi nếu join attempt/journal sai cardinality.
- UI hiện tại có nhiều label inline; cần gom mapping để tránh lệch.
- Dữ liệu cũ có thể hiển thị “không rõ”, cần chấp nhận UX này.

## Deferred

- Redesign giao diện tổng thể thuộc `008-visual-identity-product-content`.
- Tách UI/Core thuộc `006-ui-core-separation`; release này chỉ sửa các file hiện có.
