# Tasks: Request Observability và Statistics

**Input**: `specs/005-request-observability-stats/` — spec.md (Approved 2026-12-30), plan.md (3 open questions đã chốt).

**Quy tắc**: TDD bắt buộc (RED trước GREEN sau); không đổi routing semantics; không log prompt/secret; data cũ thiếu snapshot hiển thị "không rõ"; mỗi task một commit.

**Quyết định đã chốt**: thêm `ResolvedModelKey` (giữ `ModelKey` = alias); account snapshot theo **tên**; API Monitor mapping từ audit truth table.

## Phase 1: Audit truth table + RED tests

- [x] T001 [P] **Audit truth table**: lập ma trận event (received/dispatch/attempt/park/headers/finish/cancel/evict) → Live Trace state → API Monitor state → badge (priority/headers). Ghi vào `specs/005-request-observability-stats/audit-truth-table.md`; quyết định state nào giữ/map/tách/bỏ (kể cả tách client-disconnect khỏi Cancelled nếu thiếu). Đây là nguồn sự thật cho T006/T007.
- [x] T002 [P] **RED tests**: waiting slot (parked ≠ executing), combo→resolved model (1 cấp + lồng), cancel reasons (client disconnect / user-API / system shutdown-update / upstream failure), headers-sent + priority badge có evidence event, stats dimensions (resolved model + account; request count không nhân đôi khi failover), data cũ thiếu snapshot → "không rõ".

## Phase 2: Data model + snapshot

- [x] T003 **Journal/LogEntry snapshot**: thêm `ResolvedModelKey` + `AccountName` (snapshot theo tên) vào `LogEntry` + EF migration; `RequestJournalWriter.Pending` ghi model thật + account tại thời điểm dispatch/attempt. GREEN cho phần journal của T002.
- [x] T004 **TraceEvent/TraceRoute**: resolved model + cancel source (client/user-api/system/upstream) trong in-memory trace; dispatcher ghi model thật của attempt cuối + cancel source từ nguyên nhân thật. GREEN cho phần trace của T002.
- [x] T005 **Client disconnect detection**: phân biệt client ngắt kết nối với cancel từ UI/API và system cancel (shutdown/update) — plumbing + mapping vào cancel source.

## Phase 3: Mapping trung tâm + UI

- [x] T006 **Central lifecycle mapping**: một nguồn mapping duy nhất event/state → Live Trace label + API Monitor state (theo audit truth table T001); xóa/state giả; ring evict hiển thị an toàn (không "running").
- [x] T007 **UI**: `RequestTrace.razor`, `ApiMonitorPanel.razor`, `RequestDetailModal.razor`, `MonitorFormat.cs` + localization dùng mapping trung tâm; request detail hiện combo → model thật (+ đường đi nếu combo lồng); badge headers/priority theo evidence.

## Phase 4: Stats

- [x] T008 **StatsService breakdown**: theo resolved model + account (tên snapshot); request count tính một lần (attempt là chiều truy vấn riêng); data cũ thiếu snapshot → nhóm "không rõ". GREEN cho phần stats của T002.

## Phase 5: Integration

- [x] T009 **Integration test**: dispatcher với combo 1 cấp + combo lồng + failover đổi account → request info/journal/stats đúng model thật + account; request count = 1; data cũ không snapshot → "không rõ".

## Phase 6: Final

- [x] T010 Full serial suite xanh + Windows Release build 0 warning/error.
- [x] T011 Code review toàn nhánh (Critical/Important fix bằng TDD; minors ghi rulings).
- [x] T012 Convergence: đối chiếu spec/plan/tasks/verification; cập nhật ROADMAP (1.14.0); không tự promote release.

## Dependencies

- T001, T002 chạy đầu (T001 cho T006/T007; T002 RED cho T003–T008).
- T003 → T004 → T005 (data model tuần tự).
- T006 sau T001; T007 sau T006; T008 sau T003; T009 sau T003–T008.
- Phase 6 cuối.
