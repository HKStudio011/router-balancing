# Router Balancing v1.14.1 — update pipeline fixes (thay thế v1.14.0 đã revoke)

Release từ `master` sau khi v1.14.0 bị **REVOKE** (tag + release xoá 2027-01-02) vì update production thất bại 2/2 lần đúng 2:00 (Keeper handoff timeout khi còn traffic thật). v1.14.1 = toàn bộ phạm vi v1.14.0 (observability stats spec `005` + fix update pipeline incl. #92 idle-grace — chi tiết: `specs/005-request-observability-stats/release-notes-v1.14.0.md`) + #93 + #94 + #95.

## Mới trong v1.14.1 (so với v1.14.0 đã revoke)

### Fix timeout handoff — #95 (sự cố production 2027-01-02)

Bối cảnh: combined update fail đúng 2:00 hai lần liên tiếp; DB journal chứng minh 3 request in-flight tại cutover (completions 10:21:02/10:21:11, rồi im lặng 94s); lỗi `The operation has timed out.` = một poll `GetHandoffAsync` treo >10s không deadline (chain: `WaitForCommitAsync` → Owner `GetHandoff` → `GetObservabilityAsync` → `GetStatusAsync` live tới 2 Keeper). Sau `RecoveryRequired` combined, App/Owner/Keeper bị kill với **zero restart path** → user bỏ với app chết.

Ruling user (binding): *"chỉ đếm khi các request trong danh sách thực thi chạy xong"* → thiết kế post-drain countdown, không overall cap.

- **F1 — post-drain countdown** (`GenerationUpdateService`): bỏ cap 2 phút cố định. Đồng hồ chỉ chạy khi old Keeper `queue==0 && executions==0` sustained; còn visible work → chờ vô hạn theo spec 001 §5 (bảo vệ stream dài counters ổn định + quota-wait); residue kẹt post-drain → countdown 2ph → rollback path existing. `HandoffDrain` events (≥10s throttle, 4 counters + phase) feed supervisor idle-grace 3 phút (#92).
- **F2 — `WaitForCommitAsync` resilient**: chờ vô hạn Owner terminal state (không wall-clock deadline); giới hạn duy nhất = 30 poll lỗi **liên tiếp** (mỗi poll 10s) → `CancelHandoffAsync` best-effort → throw kèm count + last error. `HandoffWaiting` events ≥15s.
- **F3 — observability deadline + cache** (`GenerationHandoffCoordinator`): `GetStatusWithCacheAsync` 5s/lần Keeper; timeout → cached status gần nhất (clone bảo vệ cache entry khỏi mutation của caller); chưa có cache → propagate (không tổng hợp state giả); session mới → clear cache.
- **HandoffStalled (fix round F-1)**: watchdog đếm ≥10 sample lỗi liên tiếp → diagnostic event đầu tiên fire ngay, throttle ≥15s, payload {consecutiveFailures, lastSuccessfulSample, phase, elapsedSinceFirstFailureMs} — Keeper kẹt **hiện diện** trong update-progress.jsonl + App UI RecentProgress thay vì im lặng (escape hatch: cancel). Observability-only, không tác động cancel/rollback/countdown. Locking test: countdown vẫn tick khi sampling fail.
- **F4 — async drain poll**: legacy `PollUntilReadyAsync` dùng `GetTotalInFlightAsync(token)` — hết sync-over-async block pool thread qua mỗi vòng poll khi gRPC treo.
- **F5 — recovery restart**: combined `RecoveryRequired` trước đây kill App/Owner/Keeper rồi exit không restart. Giờ: tự restart app của `currentPayloadRoot` + retry-once readiness (`StartAppWithReadinessRetryAsync`); outcome vẫn `RecoveryRequired` (payload integrity chưa chứng minh — user tự xác nhận trước khi tin) nhưng không còn dead app. SingleInstanceGuard chặn double-start.
- **N-1 — cancel-safe poll**: `catch (OperationCanceledException) when (token.IsCancellationRequested)` — user cancel giữa in-flight read treo không còn bị báo oan `DrainFailed` + toast lỗi cho chính thao tác cancel; test deterministic (seam `HangInFlightReads`, không race-timing).
- Spec touch-ups tối thiểu: `001/contracts/control-plane.md` §5 (post-drain countdown clause) + `003/plan.md` T026 (idle semantics).

### #93 — UI pending-work

Update modal hiển thị `GetTotalPendingWork` cho generational path — user thấy work đang chờ thay vì modal treo im lặng.

### #94 — diagnostics

Diagnostic logging vào keeper handoff để truy nguyên nhân timeout (nền tảng cho điều tra sự cố 2027-01-02 + HandoffStalled).

## Kiểm chứng

- **TDD từng task** (RED evidence qua stash pre-fix → GREEN post-fix) + reviewer độc lập từng task; fix-round re-reviews (F-1, N-1: ADDRESSED, no new breakage); **final whole-branch review** (6d56a24..02b8faa): *With fixes* → N-1 + F-4/F-5/F-6 fixed trong `bf9a065` → scoped re-review: *All findings addressed*; **OCR delegate** (14 files, resolved rules): 0 findings.
- Full serial suite (repo gate) tại `bf9a065`: **2316 passed / 2 failed / 45 skipped** — 2 fail = `LegacyProcessReadinessTests` ×2 (env flake: CTS 5s hardcode + VM load; branch không đụng code-under-test — diff rỗng trên path đó).
- Post-merge focused (serial) tại `5e0e8da`: **213 passed / 0 failed / 17 skipped** (UpdateCoordinator|Handoff|GenerationUpdate|PackagedOwner|Supervised|ProxyHost|Recovery|PreviousRelease).
- CI PR #95: build-and-test = 1 flake parallel đã biết (`ComponentUpdateExecutorTests.ExecuteAppOnly_ReadinessFailure` — same signature PR CI #92/#94; pass master CI + serial local; branch không đụng code đó — cùng tree pass/fail khác nhau giữa 2 runner trong vài phút); fake-client = đỏ pre-existing (config stale `1.13.6.0` — xem Giới hạn).

## Giới hạn

- **Authenticode binary signing vẫn chưa có** (cần Azure Key Vault secrets) — zip ký ECDSA P-256 `UPDATE_SIGNING_KEY` (fail-closed: release không `.sig` → client từ chối update).
- Manual gates còn mở như v1.13.7: UI máy người dùng cuối, Windows logon, standard-user matrix, real rollback.
- **H1 (deadlock finalization — 94s im lặng trong journal production) còn mở**: fix này không claim giải quyết H1; failure mode không còn chết tiệt ở 2:00 (chờ khi còn visible work + HandoffStalled hiển thị stall + cancel là escape hatch). Probe quyết định: zip gốc còn trong `%TEMP%` máy production.
- Flake known: `LegacyProcessReadiness` ×2 (fail cả isolated trên machine load cao), readiness-pipe malformed-ACK dưới VM load.
- Job CI `fake-client-owner-keeper-fake-provider` đỏ **deterministic trên mọi PR** (pre-existing từ sau bump 1.14.0): `generational-request-acceptance.yml:22` hardcode `ROUTER_BALANCING_ACCEPTANCE_APP_VERSION: '1.13.6.0'` trong khi App exe là version repo — cần 1-line fix workflow, chờ quyết định riêng. Master push CI không chạy job này.
- Residual single-component gap (đã ruling — không phải defect của #95): previous-release download/verify fail → probe không chạy → vẫn dead app (không tự restart known-bad payload — design call).
