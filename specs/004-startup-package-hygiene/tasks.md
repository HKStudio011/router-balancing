# Tasks: Startup và Vệ Sinh Package

**Input**: Design documents từ `specs/004-startup-package-hygiene/`

**Prerequisites**: `spec.md`, `plan.md`, `research.md`, `data-model.md`, `quickstart.md`, `contracts/`

**Tests**: BẮT BUỘC theo AGENTS và plan: mọi production behavior change phải có RED trước implementation và GREEN sau đó.

## Phase 1: Setup và Baseline

**Purpose**: Establish repeatable evidence before production changes.

- [X] T001 Verify branch `004-startup-package-hygiene`, clean baseline cho production code, và ghi baseline test/publish evidence vào SDD ledger trong `.superpowers/sdd/plan/progress.md`.
- [X] T002 [P] Xác nhận lại các baseline đã ghi trong `specs/004-startup-package-hygiene/research.md`: ZIP 1.13.6 là 311.952.856 byte, root bootstrap PE subsystem là CUI, App publish chứa `vite-project`, và chưa tìm thấy OnnxRuntime trong publish local.

**Checkpoint**: Baseline có thể tái hiện; chưa sửa production.

## Phase 2: User Story 1 — Khởi động không hiện terminal (Priority: P1) 🎯 MVP

**Goal**: Root entry point không cấp cửa sổ terminal nhưng giữ exit code, recovery contract và diagnostic.

**Independent Test**: Publish root bootstrapper, kiểm tra PE subsystem là GUI, chạy stable launch/`--restore` fixture và xác nhận không có terminal mồ côi; failure vẫn ghi log/thông báo.

### Tests

- [X] T003 [US1] Viết RED test trong `router balancing test/Contracts/ProjectTopologyTests.cs` yêu cầu `src/RouterBalancing.LegacyMigrationBootstrap/RouterBalancing.LegacyMigrationBootstrap.csproj` dùng Windows GUI subsystem (`WinExe`).
- [X] T004 [US1] Viết RED test trong `router balancing test/Update/LegacyMigrationBootstrapTests.cs` cho failure path trước App ready: exit code/outcome giữ nguyên và diagnostic không phụ thuộc console.

### Implementation

- [X] T005 [US1] Đổi `OutputType` sang `WinExe` trong `src/RouterBalancing.LegacyMigrationBootstrap/RouterBalancing.LegacyMigrationBootstrap.csproj`.
- [X] T006 [US1] Implement failure channel cần thiết trong `src/RouterBalancing.LegacyMigrationBootstrap/Program.cs` hoặc file liên quan, dùng log file hiện có/`StartupErrorReporter`/MessageBox có kiểm soát; không đổi `--restore` contract.
- [X] T007 [US1] Audit `router-balancing/Platforms/Windows/StartupRegistration.cs` và `scripts/router-balancing-launcher.cmd`; stable layout phải ưu tiên root exe, đường được hỗ trợ không được đưa terminal trở lại.
- [X] T008 [US1] Chạy focused tests, publish lại bootstrap và kiểm tra PE subsystem = GUI; ghi kết quả vào ledger.

**Checkpoint**: US1 độc lập đạt; recovery regression xanh.

## Phase 3: User Story 2 — Root entry point có icon (Priority: P2)

**Goal**: Root exe mang icon Router Balancing hiện có tại điểm “fast start”.

**Independent Test**: Publish root exe và kiểm tra Win32 icon resource; mở Explorer/shortcut để xác nhận nhận diện.

### Tests

- [X] T009 [US2] Viết RED test trong `router balancing test/Contracts/ProjectTopologyTests.cs` yêu cầu bootstrap csproj khai báo `ApplicationIcon` trỏ tới `router-balancing/Resources/AppIcon/appicon.ico` hiện có.

### Implementation

- [X] T010 [US2] Thêm `ApplicationIcon`/link icon vào `src/RouterBalancing.LegacyMigrationBootstrap/RouterBalancing.LegacyMigrationBootstrap.csproj`; không tạo icon mới.
- [X] T011 [US2] Publish bootstrap và kiểm tra icon resource/Explorer recognition; ghi evidence vào ledger.

**Checkpoint**: US2 đạt mà không đổi branding.

## Phase 4: User Story 3 — Package chỉ chứa thành phần cần thiết (Priority: P1)

**Goal**: Loại `vite-project` khỏi App output, trace 3 DLL OnnxRuntime người dùng báo cáo, và có package guard/size evidence.

**Independent Test**: Publish App sạch; chạy `publish-component-package.ps1` với payload thật và payload giả chứa artifact bị cấm; guard phải pass package sạch và fail package vi phạm.

### Tests

- [X] T012 [US3] Viết RED test trong `router balancing test/Contracts/ProjectTopologyTests.cs` hoặc file test publish mới yêu cầu App project loại `vite-project/**` khỏi default/static web asset items.
- [X] T013 [US3] Viết RED tests trong `router balancing test/Update/ComponentPackageTests.cs` cho forbidden `vite-project/**`, `node_modules/**`, `*onnxruntime*`, nested package và required entry thiếu.
- [X] T014 [US3] Viết RED test trong `router balancing test/Update/ReleaseWorkflowTests.cs` yêu cầu workflow gọi guard trước manifest/sign/ZIP và ghi size evidence.

### Implementation

- [X] T015 [US3] Sửa `router-balancing/router-balancing.csproj` để loại `vite-project/**` khỏi publish output theo cơ chế SDK đã reproduce; không move frontend.
- [X] T016 [US3] Chạy frontend build hiện có tại `router-balancing/vite-project` và kiểm tra `router-balancing/wwwroot/build` không đổi ngoài ý muốn.
- [X] T017 [US3] Implement forbidden/required rule set trong `scripts/publish-component-package.ps1` theo `specs/004-startup-package-hygiene/contracts/package-hygiene.md`; gọi cùng rule từ `scripts/publish-legacy-bridge.ps1` nếu legacy bridge còn được workflow dùng.
- [X] T018 [US3] Thêm size evidence/report vào `scripts/publish-component-package.ps1` và `.github/workflows/release.yml`: bytes, file count, manifest entries, component sizes, so sánh baseline 1.13.6.
- [X] T019 [US3] Truy vết 3 DLL OnnxRuntime từ artifact/build thật; cập nhật `specs/004-startup-package-hygiene/research.md` với tên file/version/hash/nguồn hoặc ghi rõ chưa tái hiện. Chỉ thêm exclusion khi có bằng chứng.
- [X] T020 [US3] Nếu size giảm dưới mục tiêu 15% vì runtime bắt buộc, dừng và trình decision có số đo; không tự hạ gate.

**Checkpoint**: US3 đạt; package sạch pass, artifact bị cấm fail, size được đo.

## Phase 5: Polish và Cross-Cutting Verification

**Purpose**: Prove the whole release candidate without changing scope.

- [X] T021 [P] Chạy focused suite: `ComponentPackageTests`, `ReleaseWorkflowTests`, `ProjectTopologyTests`, `LegacyMigrationBootstrapTests`, `StableLaunchResolverTests`, startup registration tests.
- [X] T022 Chạy full serial test suite và Windows Release build; ghi counts/warnings vào ledger.
- [X] T023 Đóng package thật từ các payload đã publish, chạy smoke App/Owner/Keeper + fake request và kiểm tra root launch/start-with-Windows/recovery failure channel theo `specs/004-startup-package-hygiene/quickstart.md`. **PASS run 8 trên DESKTOP-81BG** (package SHA `EDBE589C…`, 303,798,639 B): 3 launch cycles Committed, request `GENERATIONAL_REQUEST_OK`, dataset=2, recovery OK. Kèm fix product: DI `ApiMonitorStore` (regression `67ae729`) + `CreateNoWindow` cho 21 launch site console-child (user-reported terminal). Chi tiết: `.superpowers/sdd/plan/progress.md` Task 23.
- [X] T024 Cập nhật release notes/verification với size thật, thành phần loại bỏ, OnnxRuntime trace và limitation. → `release-notes-v1.13.7.md` + `verification.md` (size 303,798,639 B / -2.61%, OnnxRuntime trace, limitations).
- [X] T025 Chạy final whole-branch review, xử lý Critical/Important findings bằng TDD, ghi rulings/minors vào ledger. → Self-review full final diff (`37ad5d9..d99dfaf`): 0 Critical/Important, 2 minors ruled accept; full serial 2293/2245/0-real-failed/45 skipped. Chi tiết: ledger Task 25.
- [X] T026 Chạy `/speckit.analyze` và `/speckit.converge`; không tự promote release. → Analyze: nhất quán spec↔implementation↔evidence, 0 mâu thuẫn Critical/Important (chi tiết ledger Task 26). Converge: T001–T026 complete; local candidate `1.13.7-local` chưa promote/phát hành; manual gates + rủi ro tồn dư đã ghi trong `verification.md` §8.

## Dependencies & Execution Order

- Phase 1 blocks tất cả.
- US1 và US2 cùng sửa bootstrap csproj nên chạy tuần tự: T003–T008 rồi T009–T011.
- US3 có thể bắt đầu sau Phase 1, nhưng T018 cần kết quả T015/T019 để đo đúng; T020 cần số đo cuối.
- Phase 5 chỉ sau khi US1–US3 xanh.

## Parallel Opportunities

- T001 và T002 có thể làm song song ở mức evidence gathering.
- T012 và T013/T014 ở các test file khác nhau có thể viết song song, nhưng cùng chạy một test project để tránh contention.
- T021 có thể chạy trước T022 để phản hồi nhanh.

## Implementation Strategy

- MVP trước: US1 (không terminal) rồi US2 (icon), sau đó US3 (package hygiene).
- Mỗi task production change phải đi qua RED → GREEN; test topology/packaging được coi là contract test cho build artifact.
- Không cắt runtime/dependency chưa chứng minh; OnnxRuntime chỉ xử lý khi trace được 3 DLL thật.
- Commit nhỏ theo logical group; không tự release.