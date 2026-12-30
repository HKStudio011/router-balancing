# Verification — 005-request-observability-stats

Ngày: 2026-12-31. Nhánh `005-request-observability-stats` (từ master `18bc341`), HEAD gồm T001–T012.

## Quy trình

SDD (subagent implementer + reviewer độc lập cho từng task). Mỗi task một commit; RED contract tests (T002) biến GREEN qua T003–T008; review từng task PASS/PASS-with-notes, không còn Critical/Important.

## Evidence theo task

| Task | Commit | Kết quả chính | Review |
|---|---|---|---|
| T001 audit truth table | `08fd794` | Ma trận 10 emit points → Live Trace → API Monitor → badge; D1–D11 | PASS-with-notes |
| T002 RED contract tests | `08fd794` | 26 test / 5 file, compile-FAIL chủ đích | (gộp T001) |
| T003 journal snapshot | `ce7e283` | LogEntry 4 cột + `RequestCancelSource` + EF migration (4 AddColumn nullable, an toàn DB cũ) + writer wiring | PASS |
| T004 trace resolved model + cancel source | `d75bb89` | TraceRoute.ResolvedModel (model lá, kể cả direct/pin) + TraceEvent/ApiCallRecord.CancelSource; H4-fallback Upstream/Client | PASS-with-notes (N1 IPC-safe quy ước) |
| T005 cancel plumbing tại điểm phát | `651cb87` | UserApi/System publish trước TrySetResult; nguồn đầu thắng; FIFO end-to-end verified; không double-terminal | PASS-with-notes |
| T006 LifecycleMapping + Waiting | `acfe0e0` | ApiCallState.Waiting append cuối; Parked→Waiting chỉ khi từng dispatch; evict→null | PASS |
| T007 UI | `6b047e4` (+`6260c0a` vá khóa key cancel) | Waiting label/màu/legend; modal combo→model thật + nguồn huỷ; 8 key × 2 ngôn ngữ; 4 test source-contract | PASS-with-notes |
| T008 stats breakdown | `b668ef1` (+`43270ed` fix fixture) | ByModel → ResolvedModelKey; ByAccount theo tên; data cũ → "—"; request count = 1 terminal/request | PASS-with-notes |
| T009 integration | `39f49a4` | 7 test Kestrel thật: combo 1 cấp/lồng, failover, 4 nguồn cancel end-to-end | PASS-with-notes |
| T010 suite + build | — | Full serial 2 lần: 2336 / 2289 passed / 2 failed / 45 skipped; Release build app Windows + Core **0W/0E** | — |
| T011 review toàn nhánh | `ec9fe6a` (sửa doc ComboPath stale) | 0 Critical / 0 Important; rulings 7 minor; FR-001..011 + SC-001..006 đạt | — |
| T012 convergence | commit docs này | Tick tasks; ROADMAP 1.14.0; không promote | — |

## Suite

- Observability: **38/38 GREEN** (27 contract + 7 integration + 4 UI contract, cộng các test nền).
- Full serial: 2336 total / 2289 passed / **2 failed — flake môi trường đã biết** (`LegacyProcessReadinessTests` ×2, fail cả isolated, không nằm trên path nhánh 005 đổi — điều tra riêng, ngoài phạm vi spec) / 45 skipped (acceptance explicit).
- 45 skipped = acceptance/manual gates theo thiết kế, không phải pass.

## Quy ước khóa cho tương lai (từ review T004 N1)

TraceEvent / MonitorSnapshot (ApiCallRecord) serialize JSON qua IPC KeeperEventBus — field mới chỉ append CUỐI record, enum chỉ append MEMBER, không rename (additive-safe 2 chiều, STJ deserialize theo tên).

## Hạn chế / rủi ro còn lại

1. Flake `LegacyProcessReadiness` ×2 fail cả isolated — nghi environment (spawn process + AV/log access denied); cần điều tra riêng, không chặn spec này.
2. Minors đã ruling ACCEPT (xem ledger T011): ModelKey cột chết, dead code TraceColors, pulse trực tiếp, CSS coupling ring Waiting, case méo H4-infer, CompletedAt trôi ms.
3. **Chưa merge/chưa release**: nhánh chờ user GO mở PR → merge → release 1.14.0. Không tự promote.
