# Tasks: Component-Aware Update

**Input**: `spec.md`, `plan.md` trong `specs/003-component-aware-update/`.

**Tests**: TDD bắt buộc; mọi production behavior change phải có RED trước implementation và GREEN/evidence sau. Không tạo worktree.

## Phase 1: Setup và acceptance scaffolding

- [X] T001 Tạo branch `feat/component-aware-update` và ghi approved `spec.md`/`plan.md`/`tasks.md` làm nguồn sự thật.
- [X] T002 [P] Tạo isolated component-update fixture trong `router balancing test/Update/`: temporary install/state/AppData, exact PID cleanup, released-binary resolver và evidence artifacts; cấm production paths/quota. Focused 4/4; full suite 1834/0/20.
- [X] T003 [P] Tạo interactive UI-readiness harness chứng minh được App vượt loading và fake request hoàn tất trên Windows desktop/VM; không thay bằng process health. CDP/WebSocket + localized DOM oracle 7/7; full suite 1841/0/20.
- [X] T004 [P] Tạo fake HTTP provider/HTTP client fixture có prompt/response markers, method/path/count capture và dataset readers để assert đúng nội dung một lần. Real forced-SSE aggregation + dataset 4/4; full suite 1845/0/20.

## Phase 2: Baseline RED và foundational contracts

**Checkpoint bắt buộc:** Không bắt đầu production change khi baseline và guard-cleanup strategy chưa rõ.

- [X] T005 [US1] Viết RED fresh-extract: root entry start được App/Owner/Keeper, UI sẵn sàng và fake request thành công trên AppData sạch. Baseline FAIL đúng vì generation-only thiếu root `router-balancing.exe`; full suite 1845/0/21.
- [X] T006 [US2] Viết RED component matrix: App-only giữ backend, Keeper-only dùng handoff, Owner-only reconnect, component ngoài manifest không bị đụng. Baseline FAIL vì `ComponentUpdateManifest`/planner chưa tồn tại.
- [ ] T007 [US4] Viết RED Dataset Export: enabled/custom path và prompt/response trước/trong/sau update/restart đúng một lần, drain trước Keeper retire.
- [ ] T008 [US4] Viết RED Start with Windows: `startWithWindows=true` trước update, registry trỏ entry tồn tại và đăng xuất→đăng nhập mở App + fake request. **DEFERRED 2026-12-14 cùng T020 theo quyết định của người dùng; không phải PASS.**
- [X] T009 [US3] Viết RED forced startup failure sau copy: previous-tag được tải/verify, failed payload bị dọn và released `v1.12.4` mở lại + request thành công. Contract RED vì `PreviousReleaseRecovery` chưa tồn tại; thêm missing/invalid-signature cases.
- [X] T010 [US3] Layout/process spike chứng minh cách gỡ migration guard mà không phá apphost/entry point; ghi quyết định vào `plan.md` hoặc dừng design nếu không khả thi. **Khả thi:** giữ root single-file apphost, dừng nested processes, clean ephemeral launch/role runtime, quarantine migration payload tới root readiness và ghi stable `bundle.json` khớp disk. Spike test hai lần start chỉ vào root App, persistent DB/manifest hợp lệ; focused 45/45 và full serial suite 2052 total/2029 passed/0 failed/23 skipped. T033 triển khai theo decision 2026-12-14.
- [X] T011 [P] [US2] Viết contract tests cho `ComponentUpdateManifest`: changed components, hashes, protocol compatibility, entry/readiness fields và reject thiếu payload. Cùng `ComponentUpdatePlannerTests` với T006, RED vì contract chưa tồn tại.
- [X] T012 [P] [US5] Viết contract tests cho shared update progress/outcome: mọi phase có timestamp, terminal state và không secret/prompt body. `UpdateProgressReporter` 4/4 PASS.

## Phase 3: User Story 1 — Fresh install và một entry point 🎯 MVP

- [X] T013 [US1] Implement `ComponentUpdateManifest` và outcome models trong `src/RouterBalancing.Contracts/Updates/` từ T011/T012. Planner focused 8/8; full suite 1856/0/22.
- [X] T014 [US1] Implement `scripts/publish-component-package.ps1`: một package, đủ root/dependency entry points, không outer+nested+LegacyBackup; thêm package smoke tests. RED missing script → GREEN 2/2; full suite 1862/0/23.
- [X] T015 [US1] Implement start/attach dependency resolver trong `router-balancing/Services/OwnerControlClientFactory.cs` và Owner/Keeper launch path; fresh state không cần `owner-launch.json`. Current payload inspector/root resolver focused xanh; legacy-hop regression xanh; full suite 1869/0/23.
- [X] T016 [US1] Tách persistent data và runtime role/epoch/named-pipe state; invalid runtime không chặn khởi động, persistent failure có actionable error thay vì loading vô hạn. Runtime override, malformed role recovery và legacy compatibility focused xanh; full suite 1869/0/23.
- [ ] T017 [US1] Chạy fresh-extract + second-start + corrupted-runtime acceptance; PASS UI/request và giữ DB/settings/dataset. **DEFERRED 2026-12-14 theo quyết định của người dùng; không phải PASS và vẫn chặn release.** Không tiếp tục scheduled-task helper trong Windows Sandbox sau ba hướng thất bại; runner thử nghiệm được archive ngoài repo. Chi tiết evidence và lựa chọn khi resume nằm trong `interactive-acceptance.md`. Root cause `Loading...` vẫn chưa được chứng minh.

**Checkpoint:** Người dùng quyết định defer T017 vào 2026-12-14 và cho phép tiếp tục các noninteractive tasks; defer không được tính là đạt acceptance và vẫn chặn release.

## Phase 3A: Full-project remediation trước khi mở rộng updater

- [X] T043 Cô lập test paths khỏi real AppData/shared staging; chuyển Owner queue/status khỏi sync-over-async, serialize restart/channel lifetime và thêm bounded waits cho generational update. Không thay đổi `autostart` hoặc thêm `Blazor.start()`; root cause `Loading...` cần runtime evidence. Commits `3c7ad58`, `0d04bbf`, `68e5295`, `2bdda52`; independent re-review Ready Yes; CI 48439627265 PASS 1909 total/1886 passed/0 failed/23 skipped. Acceptance 48439627272: request/simulated-update/Dataset PASS (3 request IDs/records, UI closed); overall workflow chỉ còn chặn tại RDP fresh-UI cần restart/Windows VM, T017/T020 vẫn mở. Legacy sync compatibility surface/Dispose là documented Minor, không claim đã loại bỏ.
- [X] T044 Sửa updater/rollback safety theo review: destructive cleanup, atomic update/recovery, controlled-rollback quiescence/withdrawn/atomic withdrawal và terminal outcome sau readiness phù hợp contract. Previous stable rollback dùng verified restore + clean runtime + normal start + owned health, không CDP. Independent re-review không còn Critical/Important. CI 48761071779 PASS. Acceptance 48761071786: request/simulated-update/Dataset PASS (3 request IDs/records, UI closed); overall workflow chỉ còn fresh-install RDP prerequisite T017/T020. Commits `f57df92`..`d6416ba`.
- [X] T045 Sửa Dataset writer ownership giữa Keepers, `Capture`/dispose race, settings recovery/restart/path change và parser disposal; hoàn thành lại T018/T019 bằng in-flight/two-process/exactly-once evidence. Commits `71f8f69`, `249de79`; CI 48838613743 PASS 1965 total/1942 passed/0 failed/23 skipped. `DrainDataset` có deadline, processing/pending verification và reversible resume; two-Keeper seal/drain/rollback tests PASS. Acceptance 48838613811 Dataset PASS bốn request/record với in-flight parent-wait, graceful old-App exit và per-ID content oracle.
- [X] T046 Sửa request/auth/update identity và sidecar: bounded non-2xx body+watchdog, Responses terminal enforcement, auth generation, queue identity, update fencing, proxy signaling và transport/process lifetime. Commit `91d78e0`; clean CI 48935237593 PASS 1984 total/1961 passed/0 failed/23 skipped. Non-2xx cap+watchdog, Responses EOF terminal, auth refresh generations, snapshot v2 identity, run fencing/download isolation, sidecar failure/cancellation/idle cleanup, 32MiB gRPC transport và process/stream disposal đều có RED→GREEN. Acceptance 48935237536: request/simulated-update/Dataset PASS; workflow tổng chỉ còn fresh-install `InstallRdpSessionHost` cần interactive VM, T017/T020 vẫn mở.
- [X] T047 Xử lý remaining UI/provider/test-oracle defects có production impact; ưu tiên safety/correctness trước coverage cosmetics. Đã fix ordered trace delivery/purge, proxy host/override/validation, reasoning efforts tri-state, update cancellation/redaction, direct cooldown, latest preview, relay per-generation cursor, rollback directory entries, SQLite shared RPM/TPM + busy retry và Dataset writer open race. Full local suite 2051 total/2028 passed/0 failed/23 skipped; clean CI 49056467357 PASS 2047 total/2024 passed/0 failed/23 skipped. Acceptance request/simulated-update/Dataset PASS; overall chỉ còn fresh-install `InstallRdpSessionHost` cần interactive VM, T017/T020 vẫn mở. Deferred minors được ghi trong `.superpowers/sdd/plan/progress.md`; không merge/release/promote.

**Checkpoint:** Mỗi task phải có RED → focused GREEN và affected acceptance trước khi chuyển batch; T043 là điều kiện để chạy lại full suite trên máy có dữ liệu thật.

## Phase 4: User Story 4 — Dataset Export và Start with Windows

- [X] T018 [US4] Implement bounded Dataset writer drain trước Keeper shutdown/retire trong `DatasetSink.cs`/lifecycle; timeout phải log và không giả drain thành công. `DrainDataset` chạy sau seal/public-writer drain và trước activation; processing timeout/pending remainder không được accepted, RPC deadline và failed resume đều fail closed. Dispose có final drain + post-wait pending log. DatasetSink 57/57, DatasetHandoff 3/3, GenerationLifetime 4/4 và affected handoff suites PASS; clean CI 48838613743 PASS. Legacy acceptance ghi dataset trước graceful old-process exit.
- [X] T019 [US4] Chạy Dataset update/restart acceptance: request khi UI đóng, append không overwrite, không duplicate/mất record và giữ enabled/custom path. Acceptance 48838613811 Dataset PASS với bốn request ID/record khác nhau trước/trong/sau update/restart, `requestsWithAppUiClosed=true`, `inFlightUpdateWindowObserved=true`, parent-wait + graceful old-App exit, `datasetLastWriteUtc <= oldProcessExitUtc`; final oracle đọc và kiểm tra prompt/completion từng ID đúng một lần. Workflow tổng chỉ còn chặn tại fresh-install `InstallRdpSessionHost` cần interactive VM; T017/T020 vẫn mở.
- [ ] T020 [US4] Sửa startup entry/registry contract trong `StartupRegistration.cs`/package launcher và chứng minh Windows logon mở App + fake request. **DEFERRED 2026-12-14 theo quyết định của người dùng; không phải PASS và vẫn chặn release.**

**Checkpoint:** Dataset đã đạt. Người dùng defer Windows-logon vào 2026-12-14 và cho phép mở rộng component updater bằng noninteractive tests; Windows-logon vẫn chưa đạt và tiếp tục chặn release.

## Phase 5: User Story 2 — Component-aware update

- [X] T021 [US2] Implement App-only planner/executor trong `RouterBalancing.Updater/`: chỉ App đóng/copy/start/check; Owner/Keeper PID và public socket không đổi. Executor prevalidate candidate/non-App hashes + disk manifest, stage/swap App và stable manifest, capture process identity ngay sau spawn, rollback readiness/move failures và chỉ kill exact App (không process tree). Independent review Critical/Important đã fix có regression coverage; related suites 53/53, executor 13/13, full serial suite 2065 total/2042 passed/0 failed/23 skipped. Production package/signature wiring thuộc T028+ và full acceptance thuộc T038.
- [X] T022 [US2] Tích hợp Keeper-only plan với `GenerationUpdateService`: candidate handoff, drain, Dataset drain, pre-commit candidate rollback và retire đúng PID. `PrepareKeeperOnlyAsync` validate plan/disk manifest, exact component file sets và unchanged App/Owner hashes rồi tái sử dụng full handoff hiện có. Independent review: omitted-file và lifecycle gaps đã fix; explicit integration bằng real Keeper binary chứng minh commit + Dataset trước activation và pre-commit rollback + candidate retirement. Focused 39/39, integration 2/2, full serial suite 2072 total/2047 passed/0 failed/25 skipped. Production package/signature wiring thuộc T028+ và full acceptance thuộc T038.
- [X] T023 [US2] Implement Owner-only planned disconnect: authenticated Begin/Resume RPC chặn toàn bộ public admission và drain writer leases; `GenerationReconnect` qua stdin giữ nguyên Keeper PID, stable-root/component hashes được prevalidate trước disconnect, LAN bind được giữ và exact-process reconciliation/rollback xử lý cancellation, natural exit, cleanup failure. Independent review Ready: Yes, không còn Critical/Important; focused 35/35, hai explicit real-Owner integrations PASS, full serial suite 2089 total/2062 passed/0 failed/27 skipped. Multi-generation list/control lease là Minor đã ghi trong progress, không chặn Owner-only. Production package/signature wiring thuộc T028+ và full acceptance thuộc T038.
- [X] T024 [US2] Implement full combined executor theo mixed-payload protocol trong plan: Keeper handoff từ final candidate, Owner qua intermediate package, stable Keeper swap có backup, App cuối cùng, final manifest khớp disk và launch record chỉ trỏ stable root với `currentPayload=true` sau final validation. Exact component sets, staged drift, post-activation outcome và recovery-backup retention đều có regression. Independent review Ready: Yes; combined matrix 12/12, affected suites 39/39, real Keeper handoff 2/2 và real cold restart generation/stable records 2/2 PASS. Full serial suite 2104 total/2075 passed/0 failed/29 skipped. Production package/signature wiring thuộc T028+ và full acceptance thuộc T038.
- [X] T025 [US2] Implement `PreviousReleaseRecovery`: previous-tag download/signature verify, chỉ restore component bị lỗi và chỉ ghi `RolledBack` sau clean runtime + normal start + owned health. Fake request/UI acceptance được kiểm riêng, không dùng CDP cho previous stable. Focused 3/3; full suite 1856/0/22.
- [X] T026 [US2] Implement component-scoped file/process cleanup và queued/in-flight gate: Owner-owned timeout + authenticated `CancelHandoff` dùng controlled rollback, cancellation đi qua pre-commit RPC và dừng ngay trước `CommitActivation`; partial Cutover luôn withdraw Holding requests. Remote `Aborted` snapshot chỉ trả sau cleanup đúng handoff/generation identity; retirement tasks được chia sẻ, `RetireAllAsync` cover in-flight/failed tasks và fault không bị quên. Independent review Ready: Yes; affected suites 41/41, real Keeper integration 5/5, real gRPC Aborted/unregistered và concurrent/failure retirement PASS, full serial suite 2117 total/2086 passed/0 failed/31 skipped.

**Checkpoint:** App-only, Keeper-only, Owner-only và combined success/failure matrix đều có artifacts.

## Phase 6: User Story 3 — Package updater và migration từ released `v1.12.4`

- [X] T027 [US3] Implement previous-release precheck trước App cũ thoát: resolve đúng current release tag qua `/releases/tags/{tag}`, HEAD-check cả ZIP/signature và fail closed khi thiếu rollback source; không fallback sang release cũ hơn. Legacy/generational precheck cancellation và finalization transition đều atomic, không đóng drain hoặc gọi Prepare sau cancel. Independent review Ready: Yes; focused 7/7, update services/coordinator suites 59/59, full serial suite 2125 total/2094 passed/0 failed/31 skipped.
- [X] T028 [US3] Implement package updater supervisor: `PackageUpdateSupervisor` verify ECDSA trước extract, safe unique staging, revalidate manifest/protocol/full hashes và chỉ start `App/RouterBalancing.Updater.exe` từ package mới. Launcher giữ process/commit monitoring, cleanup chỉ prepared staging sau confirmed exit và không đảo outcome; natural-exit identity read cũng fail safe mà không nới exact verification. Independent review Ready: Yes; supervisor+launcher 13/13, affected group 37/37, identity tests 10 lần liên tiếp PASS, full serial suite 2133 total/2102 passed/0 failed/31 skipped. T029 sẽ chứng minh self-update và forced crash recovery.
- [ ] T029 [US3] Chứng minh updater của release B thực hiện A→B và updater mới của B/C được dùng ở update kế tiếp; forced included-updater crash được supervisor phát hiện và gọi previous-release recovery. **Implementation đã có independent `--supervise` từ verified staging, A→B→C self-update và App-only crash recovery + owned health PASS; higher-epoch handoff regression PASS. Full serial suite 2142 total/2109 passed/0 failed/33 skipped và independent review Ready: Yes. Tuy nhiên standard-user packaged smoke vẫn bị skip trong môi trường elevated này nên acceptance chưa đạt; không đánh dấu hoàn tất và vẫn chặn release.**
- [X] T030 [US3] Implement migration guard success path trong `src/RouterBalancing.LegacyMigrationBootstrap/`: metadata/package staging rồi `StartAppAndWaitAsync` trước khi ghi `Committed` kèm App PID; readiness failure không ghi commit giả (T032 chuyển failure này sang previous-package rollback). Focused LegacyMigrationBootstrapTests + LegacyGenerationMigrationTests 39/39, independent review Ready: Yes, full serial suite 2142 total/2109 passed/0 failed/33 skipped.
- [X] T031 [US3] Implement pre-copy failure path: lỗi metadata/staging đi qua copied restore watcher; vì outer updater đã thay root entrypoint, watcher restore shipped `LegacyBackup/v1.12.4` với hash prevalidation/rehash, quarantine runtime tạm và start legacy App bằng owned readiness trước `RolledBack`. Không có previous-tag download/HTTP dependency và không thêm skip-restore flag gây migration loop. Focused LegacyMigrationBootstrapTests + LegacyGenerationMigrationTests 39/39, independent review Ready: Yes, full serial suite 2142 total/2109 passed/0 failed/33 skipped; không cần production behavior change.
- [ ] T032 [US3] Implement post-copy/startup rollback: tải previous-tag, verify, xóa failed manifest, restore `v1.12.4` và chứng minh owned health/request/settings/dataset. Không yêu cầu UI/CDP evidence cho previous stable. **Implementation đã có verified flat/component recovery, exact candidate cleanup, previous trust tách candidate key và safe preflight cho payload+metadata. App/Owner/Keeper crash và real process lifecycle/owned-health matrix 6/6 PASS; recovery suite 13/13, migration suite 32/32, independent review Ready: Yes, full serial suite 2154 total/2116 passed/0 failed/38 skipped. Tuy nhiên real released `v1.12.4` fake-provider request/settings/dataset acceptance chưa chạy nên task vẫn mở và tiếp tục chặn release.**
- [X] T033 [US3] Implement guard cleanup theo T010; non-migration outer hash/set prevalidation, exact nested stop, reversible payload/runtime quarantine, stable manifest + final disk validation và root readiness. Phase journal được tạo trước move đầu tiên: mọi pre-`ReadyToDelete` state restore/retry trước resolver, chỉ post-outcome phase mới resume deletion; partial write, mid-quarantine, locked evidence và next-start crashes đều có regression. Focused bootstrap/resolver 49/49, real published-process cleanup + second bootstrap PASS, independent review Ready: Yes, full serial suite 2164 total/2125 passed/0 failed/39 skipped.
- [X] T034 [US3] Verify offline/missing-previous/invalid-signature luôn trả `RecoveryRequired`, không giả `RolledBack` và không xóa evidence. Flat missing/offline, watcher failure và real supervisor offline đều giữ failed payload/manifests; outer/inner prepared evidence chỉ dọn sau `Committed`/`RolledBack`. Launcher-level offline giữ 2 prepared dirs và positive rollback dọn 2 dirs; mutation revert outer cleanup fail đúng 2→1 trước khi restore fix. App crash regression PASS, independent review Ready: Yes, full serial suite 2170 total/2128 passed/0 failed/42 skipped.

**Checkpoint:** Migration success, rollback thật và updater self-update đều đạt trên released binaries.

## Phase 7: User Story 5 — Progress và cleanup hoàn chỉnh

- [X] T035 [US5] Nối progress reporter vào mọi updater/guard/supervisor phase; App cũ thoát vẫn thấy download/drain/component updates/startup/readiness/rollback và terminal outcome. Approved shared JSONL journal với runtime-root path, redaction, named-mutex append, crash-tail/newline recovery, live disk+memory events và terminal chronology. UI đọc latest phase/time với expiry reschedule; component/Keeper rollback và actual process-start events đầy đủ. Journal suite 12/12, coordinator 24/24, affected suites 115/115, offline journal acceptance 2/2; drain `await pollTask` regression 12/12. Independent review Ready: Yes, full serial suite 2182 total/2140 passed/0 failed/42 skipped.
- [ ] T036 [US5] Chứng minh cleanup sau success/failure/rollback: xóa staging/candidate/shadow/failed manifest, giữ DB/settings/dataset và không còn candidate process.
- [ ] T037 [US5] Audit logs/outcomes không chứa API key, capability, private signing material hoặc prompt/response body; thêm redaction tests cho diagnostics mới.

## Phase 8: Full verification, review và convergence

- [ ] T038 Chạy full acceptance trên clean runner/Windows VM bằng standard user: fresh, App-only, Keeper-only, Owner-only, combined, migration, updater self-update và forced failures; mọi scenario `failed: 0`, `skipped: 0` và đủ artifacts.
- [ ] T039 Chạy full .NET serial suite và Windows Release build; ghi counts/warnings/FileVersion/package size vào `specs/003-component-aware-update/verification.md`.
- [ ] T040 Chạy OCR Delegate review cho manifest/updater/supervisor/guard/recovery/process cleanup; sửa Critical/Important bằng TDD và rerun affected acceptance.
- [ ] T041 Đánh giá phạm vi `security-audit` cho previous-release download, signature/path/process handling; chỉ chạy full workflow nếu yêu cầu bảo mật biện minh và sửa findings bằng TDD.
- [ ] T042 Chạy `/speckit.analyze` và `/speckit.converge`; cập nhật verification/limitations và chỉ sau đó xin quyết định release riêng, không tự promote latest.

## Dependencies & Execution Order

1. T043–T047 full-project remediation theo approved direction; T043 hoàn tất trước khi chạy full suite trên máy có dữ liệu thật.
2. T001–T004 setup → T005–T012 baseline/contracts → T013–T017 fresh startup; T018–T020 compatibility phải đạt trước component update mở rộng.
3. T021/T022 có thể theo App/Keeper tracks nhưng phải hội tụ T024–T026 trước combined acceptance.
4. Owner T023 phải đạt trước combined T024 và migration matrix cuối.
5. Guard cleanup spike T010 là blocker cho T030–T033; package updater T028–T029 cũng phải chứng minh supervisor trước khi bỏ installed/shadow updater.
6. T038–T042 chỉ sau khi mọi story checkpoint có evidence; release là quyết định riêng của người dùng.
7. T010 được ưu tiên tiếp theo sau deferral. T008/T017/T020 được defer theo quyết định người dùng ngày 2026-12-14, cho phép noninteractive implementation tiếp tục nhưng không được đánh dấu PASS; mọi gate bị defer phải được hoàn tất trước release.

## Parallel Opportunities

- T002–T004 là các fixture độc lập.
- T005–T009 là các baseline reproductions độc lập, nhưng cùng file phải tuần tự khi chỉnh sửa.
- T011/T012 là contract tracks độc lập.
- T018–T020 có thể tiến hành song song sau fresh startup, miễn cùng lifecycle file được khóa tuần tự.
- T021/T022 có thể phát triển song song sau foundational contracts; T023–T026 hội tụ trước combined tests.

## Implementation Strategy

- Mỗi task bắt đầu bằng failing test/reproduction tương ứng và kết thúc bằng focused GREEN; không gom nhiều production changes không liên quan.
- Không đánh dấu story hoàn thành bằng `Committed`, process health hoặc fake response riêng lẻ.
- Nếu một fix thất bại ba lần hoặc phát sinh thêm abstraction không cần thiết, dừng và đưa vấn đề lại cho người dùng thay vì thêm workaround.
- Không merge/promote/release trước full verification, independent review và quyết định riêng của người dùng.
