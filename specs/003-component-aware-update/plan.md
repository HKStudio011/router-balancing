# Implementation Plan: Component-Aware Update

**Branch**: `feat/component-aware-update` | **Date**: 2026-12-07 | **Spec**: [spec.md](spec.md)

**Input**: Approved feature specification từ `specs/003-component-aware-update/spec.md` và code survey của released `v1.12.4`, current Updater, Owner/Keeper handoff, Dataset Export và StartupRegistration.

## Summary

Thay bridge outer/nested/LegacyBackup bằng một package có signed component manifest. App có một entry point tự start/attach được dependency; updater chỉ thay đổi component được chọn. App-only giữ backend, Keeper-only tái sử dụng handoff hiện có, Owner-only dùng planned disconnect và reconnect. Previous release được tải từ GitHub khi cần rollback, không nhét vào package.

Các update từ runtime mới chạy updater từ package vừa tải sau signature/manifest verification nên updater có thể tự update giữa các release. **Release ruling 2026-12-17:** không còn ship `LegacyMigration/package.zip`, `.sig` hoặc `LegacyBackup/v1.12.4`; đây là legacy artifacts đã lỗi thời theo quyết định của người dùng. Component package stable-launch trực tiếp từ root, previous release chỉ được tải on-demand khi recovery cần và manual first-hop acceptance vẫn phải ghi evidence. Một supervisor nhỏ, không chứa versioned update logic, theo dõi package updater và gọi recovery khi updater crash.

## Technical Context

**Language/Version**: C# / .NET 10; PowerShell 7 cho package/release/acceptance scripts.

**Primary Dependencies**: Existing `RouterBalancing.Updater`, `GenerationUpdateService`, `GenerationHandoffCoordinator`, `OwnerControlClientFactory`, `DatasetSink`, `AppSettingsService`, `StartupRegistration`, `System.IO.Compression`, ECDSA release verification, xUnit v3.

**Storage**: Signed component manifests/packages; existing SQLite settings/journal và Dataset JSONL dưới resolved data directory. Runtime role/epoch/named-pipe state là ephemeral. Previous-tag/recovery metadata không chứa secret.

**Testing**: xUnit unit/integration tests, released-binary process tests, package smoke, real prompt/response assertions, interactive Windows UI readiness, Windows logon tests, GitHub Actions standard user, fake HTTP provider.

**Target Platform**: Windows x64 desktop; migration source chỉ released `v1.12.4` trong acceptance đầu tiên.

**Project Type**: .NET MAUI desktop + console updater/migration guard + Owner/Keeper services + release tooling.

**Performance Goals**: Không thay request/handoff hot paths; progress có timestamp; download hiển thị byte/% khi biết; không restart component ngoài manifest; không giữ candidate/staging vô hạn.

**Constraints**: Không outer+nested+LegacyBackup; component-scoped file/process changes; exact PID cleanup; previous release verify bằng production trust root; rollback cần mạng; không production AppData/provider quota; TDD RED trước production change.

**Scale/Scope**: App/Keeper/Owner manifests và update flows, một migration guard, Dataset/Start-with-Windows compatibility, acceptance matrix. Không viết lại balancer/providers hoặc tạo permanent updater-first architecture.

## Constitution Check

`.specify/memory/constitution.md` chưa định nghĩa project-specific gates ngoài AGENTS/spec. Không có constitution violation cần miễn trừ.

Áp dụng bắt buộc: `Nullable`/`ImplicitUsings`, XML docs cho public API, không secret/prompt body trong logs, small conventional commits, focused/full tests, independent review và Spec Kit convergence.

**Post-design re-check:** PASS với điều kiện migration guard cleanup được spike chứng minh trước khi implement. Nếu spike thất bại, không được âm thầm giữ guard thành một hệ thống starter phức tạp mới.

## Project Structure

### Documentation (this feature)

```text
specs/003-component-aware-update/
├── spec.md              # Approved requirements/acceptance
├── plan.md              # Technical approach và phase gates
└── tasks.md             # TDD execution tasks
```

### Source Code (repository root)

```text
src/
├── RouterBalancing.Contracts/
│   └── Updates/
│       ├── ComponentUpdateManifest.cs      # manifest/schema/component identities
│       └── ComponentUpdateOutcome.cs       # Committed/RolledBack/RecoveryRequired
├── RouterBalancing.Core/
│   ├── Dataset/DatasetSink.cs             # bounded drain trước Keeper retire
│   └── Update/
│       ├── PreviousReleaseRecovery.cs     # previous-tag download/verify/component restore
│       ├── PackageUpdateSupervisor.cs     # launch/monitor extracted updater, crash recovery
│       └── UpdateProgressReporter.cs      # shared phase/progress diagnostics
├── RouterBalancing.SocketOwner/
│   ├── Program.cs                         # Owner lifecycle/reconnect contract
│   └── Generations/
│       └── GenerationUpdateService.cs     # reuse Keeper handoff, không tạo path song song
└── RouterBalancing.LegacyMigrationBootstrap/
    └── MigrationGuard.cs                  # migration-only startup/recovery guard

RouterBalancing.Updater/
├── Program.cs                              # component-plan entry/progress
├── ComponentUpdatePlanner.cs              # manifest → App/Keeper/Owner actions
└── ComponentUpdateExecutor.cs             # scoped file/process transitions

router-balancing/
├── Services/OwnerControlClientFactory.cs  # start/attach Owner từ current payload khi cần
├── Services/SocketOwnerProxyHost.cs       # detach UI, giữ backend theo component contract
└── Platforms/Windows/StartupRegistration.cs

scripts/
├── publish-component-package.ps1          # một package, component manifest, không nested backup
└── Invoke-ComponentUpdateAcceptance.ps1

router balancing test/
├── Update/ComponentUpdateManifestTests.cs
├── Update/ComponentUpdatePlannerTests.cs
├── Update/ComponentUpdateAcceptanceTests.cs
├── Update/MigrationGuardTests.cs
├── Update/PreviousReleaseRecoveryTests.cs
├── Update/StartupRegistrationAcceptanceTests.cs
└── Dataset/DatasetUpdateAcceptanceTests.cs

.github/workflows/
└── component-update-acceptance.yml        # isolated standard-user acceptance/artifacts
```

**Structure Decision**: Reuse existing Updater và Keeper handoff thay vì tạo update engine thứ hai. Manifest/planner quyết định component actions; executor chỉ thực hiện actions được phép. Migration guard nằm riêng để released updater cũ có thể start nó, nhưng không được trở thành một hệ thống migration song song sau khi success.

## Implementation phases

### Phase 0 — Baseline reproduction và feasibility spikes

- Tạo isolated acceptance fixture với fake provider, real prompt/response assertions và process/file evidence.
- Viết RED cho fresh-extract startup, App-only backend lifetime, dataset sau update/restart, Start with Windows và forced startup failure.
- Interactive UI readiness và Windows-logon được người dùng defer từ 2026-12-14; không tiếp tục scheduled-task helper trong Windows Sandbox. Khi resume, dùng external interactive Windows VM hoặc ephemeral autologon được duyệt riêng theo `interactive-acceptance.md`; không hạ tiêu chí xuống process health hoặc chấp nhận credential-only process cho CDP/DOM evidence. Các noninteractive tasks tiếp tục nhưng deferral vẫn chặn release.
- Layout spike cho component manifest, extracted package updater/supervisor và migration guard cleanup: root entry point, App payload, Owner/Keeper paths, cách chạy updater từ staging và cách gỡ guard mà không phá apphost/startup.
- **Gate:** không implement production change nếu chưa reproduce hoặc chưa có cleanup strategy khả thi.

### T010 guard-cleanup spike — quyết định 2026-12-14

**Kết luận: khả thi mà không tạo stable launcher mới.** Giữ nguyên root single-file `router-balancing.exe`, `router-balancing.runtimeconfig.json` và `hostfxr.dll`; không thay root apphost bằng App apphost vì managed payload/runtimeconfig của App nằm dưới `App`. Sau cleanup, `StableLaunchResolver` đọc current root `App`/`Owner`, còn `OwnerControlClientFactory` start current root Owner khi launch/role runtime cũ đã được dọn.

T033 phải triển khai cleanup theo chuỗi an toàn sau:

1. Prevalidate current root payload và stable manifest candidate trước thay đổi. Dừng và chờ đúng nested App/Owner/Keeper PIDs; không xóa payload đang chạy.
2. Giữ DB/settings/dataset và persistent data khác. Chỉ dọn ephemeral `owner-launch.json` cùng role/epoch runtime cũ để App root không attach hoặc start lại Owner nested.
3. Sau khi processes đã dừng, quarantine `LegacyMigration`, `LegacyBackup`, `LegacyRecovery.ps1/.cmd`, `legacy-migration.json`, generated `router-balancing-launcher.cmd`/`start-current-generation.ps1` và nested `Generations`; giữ quarantine cho tới khi root readiness thành công. Không xóa vĩnh viễn trước readiness.
4. Ghi stable `bundle.json` từ migration manifest sau khi loại migration-owned entries và hash mọi file còn lại. Final disk/manifest phải pass `GenerationPackageInspector.ValidateCurrentPayload`; không giữ nested generation, journal hoặc unlisted launcher trong stable layout.
5. Start root App và xác nhận readiness trước khi xóa quarantine/kết thúc cleanup. Failure phải khôi phục quarantine/runtime phù hợp và trả `RecoveryRequired`; không ghi cleanup Committed hoặc tạo migration loop.

Spike test `StableLaunch_AfterMigrationCleanup_StartsRootAppWithoutMigrationLoop` chứng minh final layout: hai lần start đều chỉ vào root App, không migration command, root apphost/persistent DB không đổi và manifest/disk hợp lệ. Focused resolver/bootstrap/Owner factory suites: 45/45 PASS.

### Phase 1 — Manifest, package và startup

- Implement manifest schema/validation và package smoke: một payload, đủ entry points, không nested previous version.
- Làm App start/attach Owner từ current payload; Owner start Keeper; fresh AppData không cần launch record cũ.
- Tách persistent data và runtime state; lỗi startup phải hiển thị actionable error thay vì loading vô hạn.
- Thêm shared progress reporter cho precheck/download/extract/drain/update/start/readiness/outcome. **T035 approved design:** append-only JSONL journal trong runtime directory, dùng chung App/updater/supervisor/migration guard; mỗi event có timestamp/phase/details đã redact/outcome, append qua named mutex chống xen dòng. App mới đọc lại journal để hiển thị phase và terminal outcome gần đây khi App cũ đã thoát. Không dùng SQLite hoặc chỉ console/in-memory; không đổi request/handoff hot paths.
- **Gate:** fresh-extract + UI + fake request + second start đạt.

### Phase 2 — Dataset và Start with Windows compatibility

- Bảo đảm Dataset writer drain trước Keeper retire; timeout có error, không silent loss.
- Test enabled/custom path và prompt/response trước/trong/sau update đúng một lần.
- Làm registry trỏ vào entry point tồn tại trong package mới; kiểm Windows logon và request sau logon.
- **Gate:** Dataset và Windows-logon acceptance đạt độc lập trước khi mở rộng updater.

### Phase 3 — App-only và Keeper-only update

- Implement manifest planner/executor cho App-only: backend/PIDs/socket giữ nguyên.
- Keeper-only: reuse `GenerationUpdateService`/handoff, candidate rollback trước commit và dataset drain trước retire.
- **T026 cancellation protocol:** handoff có Owner-owned timeout (mặc định 2 phút — countdown CHỈ chạy khi hàng đợi + danh sách thực thi của old đã rỗng, tức residue finalization/submissions giữ seal mở; khi còn work hiển thị, drain chờ vô hạn theo spec 001 và không cap tổng thời gian drain) và authenticated `CancelHandoff` cho Updater. Hai tín hiệu chỉ đi vào controlled rollback trước activation; committed handoff không cancel ngược. Cancellation được truyền qua pre-commit RPC và kiểm tra ngay trước `CommitActivation`. Đánh dấu ingress cutover ngay sau khi đổi registry ingress để mọi failure sau đó đều withdraw Holding requests. Launcher timeout phải báo cancel cho Owner và confirm terminal `Aborted`/failure thay vì chỉ nhận ACK; remote `Aborted` snapshot được đọc trước và chỉ được trả sau writer detach + candidate retirement đúng `handoffId`/generation trong snapshot; mọi retirement caller await cùng per-generation stop/dispose task, `RetireAllAsync` cover cả in-flight/failed tasks và faulted task được giữ làm terminal error. Snapshot fallback vẫn giữ generation IDs sau unregistration. Owner timeout tự rollback kể cả khi launcher biến mất.
- Component-scoped copy/delete/cleanup và previous-release recovery.
- **Gate:** App-only và Keeper-only success/failure matrix đạt; component ngoài manifest không bị ảnh hưởng.

### Phase 4 — Owner-only và combined update

- Chặn ingress, drain, stop/start Owner, reconnect Keeper và mở lại listener sau readiness.
- Owner failure phải restore Owner cũ hoặc báo `RecoveryRequired`; không giả public health.
- Combined update xử lý backend trước, App cuối cùng, chỉ component được khai báo.
- **T024 mixed-payload protocol (đã chốt với người dùng):** Keeper combined handoff chạy từ final candidate; không launch từ intermediate staging. Nếu Owner thay đổi, tạo intermediate package có Owner mới nhưng App/Keeper disk cũ để tái sử dụng Owner-only executor mà không ghi final manifest sớm. Sau backend commit, swap stable Keeper bằng backup/restore và ghi bundle khớp mixed disk; App luôn chạy cuối từ final candidate và ghi final combined manifest. Mỗi intermediate/final disk state phải qua hash validation.
- Combined Keeper handoff không ghi `owner-launch.json` tới candidate. Giữ launch record cũ trong toàn bộ mixed state; chỉ sau khi stable final bundle khớp signed candidate mới ghi record trỏ tới stable root với `currentPayload=true` để cold start dùng current-payload validation thay vì immutable generation path. `RecoveryRequired` phải giữ work/backup cho recovery, không cleanup evidence duy nhất.
- Nếu Keeper hoặc Owner đã commit mà bước sau fail, combined trả `RecoveryRequired`; không ghi `RolledBack` cho toàn bộ release khi backend mới vẫn đang chạy. Chỉ failure trước mọi component commit mới được trả outcome rollback của chính stage đó.
- **Gate:** Owner reconnect và combined ordering đạt, planned disconnect hiển thị rõ.

### Phase 5 — Package updater và migration từ released `v1.12.4`

- Implement supervisor độc lập với App process (`RouterBalancing.Updater.exe --supervise`) để verify/extract package rồi start included updater từ staging; không dùng installed/shadow updater làm update engine. Supervisor chạy từ verified package staging (không phụ thuộc App payload đang restore), sở hữu normal commit/start và crash recovery. App không kill supervisor theo timeout; restart App mới chờ exact old-App PID/start-time. Previous recovery chỉ restore component prefix và metadata đúng release, xóa failed component manifest khi previous không có manifest tương ứng. T029 chứng minh self-update A→B→C và App-only crash recovery bằng previous package + exact-PID stop + normal start/owned health; Owner/Keeper rollback dùng chung implementation ở T032.
- Chứng minh updater của release B thực hiện A→B và updater mới của B/C được dùng ở update kế tiếp; forced updater crash được supervisor phát hiện và gọi recovery.
- Precheck previous-tag/release/signature trước khi App cũ thoát. Rollback source là current release tag của app đang chạy, resolve trực tiếp `/releases/tags/{tag}`; không chọn release cũ hơn hoặc fallback khi thiếu ZIP/signature.
- Migration guard start/check App mới, phân biệt pre-copy failure và post-copy/startup failure.
- Forced post-copy/startup failure (kể cả sau backend commit) dừng exact candidate App/Owner/Keeper, tải previous full legacy package, xóa failed manifest và mở lại `v1.12.4`; không giữ stable-retry trên candidate. Supervisor dùng cùng component recovery cho một Owner/Keeper changed component rồi normal App start với named-pipe readiness. Verify owned health/request/settings/dataset. Previous stable không cần UI/CDP evidence; interactive UI acceptance vẫn riêng.
- **T032 fix 2026-12-21 (người dùng duyệt hướng A — sửa product theo US3):** hop `v1.12.4`→`v1.13.6` production là flat-swap component package (không có `LegacyMigration/`) nên `StableLaunchResolver` short-circuit sang StableLaunch, không qua `MigrateAsync`; trước fix này App startup failure ở nhánh StableLaunch chỉ ghi `RecoveryRequired` không restore, trái scenario 2/FR-008/FR-009. Fix: launch failure của App trong nhánh StableLaunch (khác identity/record failure vốn giữ nguyên `RecoveryRequired`) giờ launch `LegacyRestoreWatcher` với `downloadPreviousPackage: true` — watcher tải previous full legacy package từ GitHub, verify bằng production trust root, xóa failed payload theo `bundle.json`/`component-manifest.json`, start `v1.12.4` với owned health rồi mới ghi `RolledBack`; restore fail vẫn là `RecoveryRequired` (không giả `RolledBack`, FR-009). Unit test mới `StableLaunch_RootPayloadAppFailure_LaunchesPreviousPackageRestore`; identity failure giữ nguyên `RecoveryRequired` theo `StableLaunch_MissingBundleIdentity_ReturnsRecoveryRequired`. Acceptance T032 redesign: injection giữ port cấu hình (port Owner mới bind từ AppSettings) đến khi trace `AppStartFailed` xuất hiện rồi giải phóng, để watcher restore + start `v1.12.4` trên port tự do.
- Hoàn thiện cleanup guard theo spike; không giữ migration loop/staging sau success.
- **Gate:** migration success + rollback thật đạt; offline/missing previous release báo `RecoveryRequired`.

### Phase 6 — Full acceptance, review và release decision riêng

- Chạy fresh, App-only, Keeper-only, Owner-only, combined, migration và forced failures trên clean runner/VM.
- Chạy Dataset, Start with Windows, cleanup/process/file assertions và full .NET suite/Windows Release build.
- OCR Delegate review cho update/security-critical paths; `security-audit` nếu phạm vi yêu cầu.
- `/speckit.analyze` và `/speckit.converge`; cập nhật verification evidence.
- **Gate:** chỉ sau đó mới xin quyết định release; không tự promote latest.

## Risk và trade-off được chấp nhận

- Rollback cần GitHub/network; offline hoặc previous release bị xóa là `RecoveryRequired`.
- Owner update có planned disconnect; không thêm Owner handoff zero-downtime trong scope này.
- Component-only packages giảm payload nhưng vẫn phải chứa đủ dependency theo compatibility manifest.
- Guard là cách duy nhất để bù health-check mà released `v1.12.4` updater không có; nếu cleanup spike thất bại thì dừng thiết kế thay vì tích lũy thêm workaround.

## Full-project remediation design — approved direction 2026-12-09

### Intent và phạm vi

Xử lý findings của `.superpowers/review/full-project-2026-12-09/README.md` trước khi tiếp tục các task mở rộng updater, để không xây tính năng mới trên các đường mất dữ liệu/install/rollback đã biết. Sau remediation phải review lại bằng OCR Delegate và hoàn tất acceptance matrix; vẫn không tự promote release.

### Approaches đã cân nhắc

1. **Làm toàn bộ findings rồi review một lần:** bị loại vì regression chồng lấn, khó quy trách nhiệm và không có evidence theo từng thay đổi.
2. **Theo nhóm blocker, TDD và review sau từng nhóm — được chọn:** mỗi nhóm có failing test trước implementation, focused GREEN và acceptance tương ứng; cuối cùng chạy full suite và OCR Delegate lại.

### Các batch và dependency

- **T043 — Test/data safety và UI lifecycle:** cô lập `ProxyHostTests`/`UpdateStagerTests` khỏi real AppData/shared staging; chuyển Owner queue/status APIs khỏi sync-over-async, serialize restart/channel lifetime và thêm bounded waits cho generational update. Không chạy full suite trước khi hai shared paths được cô lập.
- **T044 — Updater/rollback safety:** chặn destructive cleanup ngoài shadow root, làm update/copy/recovery atomic theo component, sửa controlled-rollback quiescence/withdrawn/atomic withdrawal và chỉ ghi outcome sau readiness thật.
- **T045 — Dataset lifecycle:** serialize writer ownership giữa Keepers, đóng race `Capture`/dispose, khôi phục settings reload/restart/path change, dispose parser resources; hoàn thành T018/T019 bằng in-flight/two-process/exactly-once evidence.
- **T046 — Request/auth/update identity và sidecar:** non-2xx bounded body+watchdog, Responses terminal enforcement, auth snapshot generation, queue identity, update fencing, sidecar proxy signaling và transport/process lifetime.
- **T047 — Remaining UI/provider/test oracles:** các findings độc lập còn lại trong UI/providers/Stats và unsafe/weak tests, ưu tiên lỗi có production impact trước coverage cosmetics. Các TFM non-Windows chỉ là scope nếu được tuyên bố supported.

**RPM/TPM decision 2026-12-12 (user-approved):** dùng shared SQLite fixed window 60 giây thay vì per-process RAM hoặc Owner RPC. Mỗi client key có một window row; `TryEnter` và `AddTokens` dùng transaction ngắn nguyên tử trên cùng DB để old/new Keeper và late token completion không vượt quota. Window phải rollover đúng retry-after và tồn tại qua handoff/restart; không thêm IPC mới. Production dùng persistent implementation, còn in-memory implementation chỉ còn vai trò test double/legacy constructor nếu cần tương thích.

Sau T043–T047 mới tiếp tục T018–T042 theo dependencies hiện có. T043 không yêu cầu thay đổi `autostart` hoặc thêm `Blazor.start()`; Finding 01 đã bị rút. Root cause `Loading...` chỉ được đóng khi có runtime evidence.

### Quality gates mỗi batch

- Failing test/reproduction trước production change; implementation tối thiểu, focused GREEN, rồi affected acceptance.
- Không gom nhiều production changes không liên quan hoặc sửa theo phỏng đoán khi thiếu evidence.
- Không báo hoàn thành bằng process health, fake response hoặc unit test không đi qua production orchestration thật.
- Sau toàn bộ batches: full serial suite, Windows Release build, required acceptance matrix và OCR Delegate review lần nữa; mọi Critical/High mới phải quay lại TDD trước khi xin release decision.

### T044 named-pipe readiness follow-up — approved 2026-12-11

**Intent:** xác nhận đúng App process đã render Dashboard với `Proxy.IsRunning`, không để lại unauthenticated CDP listener, không ghi raw DOM/prompt/response vào recovery artifacts và luôn fail thành `RecoveryRequired` khi thiếu evidence.

**Approaches:** ACK file một lần ít code hơn nhưng để lại artifact và không giải quyết được released `v1.12.4`; CDP rồi restart tương thích legacy nhưng start hai lần và không chứng minh UI của process cuối. **Option 2 — named pipe một lần được chọn cho App mới** vì không có TCP listener, không có ACK file và có thể đóng endpoint ngay sau handshake.

**Thiết kế App mới:** launcher tạo pipe name và nonce ngẫu nhiên riêng cho lần start, truyền qua environment. Chỉ khi có cấu hình này, sau `Dashboard.OnAfterRender` đầu tiên có `Proxy.IsRunning`, App mở named-pipe server current-user-only, chờ có timeout, gửi một record không nhạy cảm gồm `PID + processStartedUtcTicks + nonce + Running` rồi đóng server. Launcher là client; nó retry có deadline, kiểm exact PID/start-time/nonce và kiểm process còn sống trước khi ghi terminal outcome. Wrong nonce, wrong process, disconnect, timeout hoặc Dashboard không render đều fail closed. Normal App start không có biến môi trường thì không tạo pipe. Không dùng raw DOM trong production exception/log/outcome.

**Legacy `v1.12.4` — approved simplified contract 2026-12-11:** previous stable không cần UI/CDP evidence. Rollback chỉ cần tải đúng previous GitHub release, verify chữ ký/hash, restore component, clean runtime tạm, giữ persistent data, start bằng entry point bình thường và xác nhận owned `/health`; thiếu evidence thì `RecoveryRequired`. Không dùng CDP, UIA, UAC hoặc restart hai lần cho legacy. Fake-provider request và interactive UI acceptance vẫn là gate riêng, không phải production rollback probe.

**Acceptance:** CDP/DOM chỉ nằm trong test project. Dashboard có dedicated status element; probe đọc exact trimmed status thay vì tìm `Running` trong toàn DOM. Test vectors phải gồm `Stopped` với trace legend `running`, localized Running/Stopped và prompt/response trong expanded modal để chứng minh không scan/log nhầm.

**Các fix cùng review pass:** giữ swap journal/backup tới khi old App ready hoặc ghi durable `RecoveryRequired`; persist existing RecoveryRequired trước mọi rollback throw; validate journal paths là exact generated direct siblings trước move/delete; thêm bounded cancellation cho submission/public-writer waits và hoàn tất waiter an toàn khi timeout. Caller cancellation phải giữ `OperationCanceledException`; shadow-cleanup failure sau commit chỉ log, không đảo outcome.

**Gates:** từng hạng mục có RED trước production change và focused GREEN; sau đó full CI, affected acceptance và independent re-review. Không merge/release/promote, không claim fresh interactive UI acceptance từ named-pipe handshake đơn thuần.
