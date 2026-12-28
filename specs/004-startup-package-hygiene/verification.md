# Verification — 004 Startup và Vệ Sinh Package

Ngày chạy: 2026-12-28. Nhánh `004-startup-package-hygiene` (base `master` tại `a7f6127`, merge `origin/master` `7a05581` tại `6b394fe`, HEAD trước fix `c82626c`).

## 1. Baseline (T001/T002)

| Mục | Giá trị | Nguồn |
|---|---|---|
| ZIP release 1.13.6 | 311,952,856 bytes | research.md, đo lại trên publish local |
| Root bootstrap PE subsystem (1.13.6) | CUI (3) | dump PE |
| App publish (1.13.6) | chứa `vite-project/package.json`, `package-lock.json`, `tsconfig.json` | liệt kê file publish |
| OnnxRuntime trong publish local | không tìm thấy (bản cài 1.13.6 có 3 DLL — xem §4) | tìm file |
| Publish local chưa nén | App 344,432,497 B; Keeper 121,495,757 B; Owner 121,660,208 B; Bootstrap 114,203,912 B | đo |

## 2. Thay đổi production theo US

### US1 — Khởi động không hiện terminal (P1)

- Root bootstrap `OutputType` WinExe (T005, test `LegacyMigrationBootstrap_PublishesGuiSubsystem` RED→GREEN). Publish candidate: PE subsystem **GUI (2)** — xác minh lại trực tiếp trên exe publish 1.13.7.
- **Bổ sung (user-reported, ngoài thiết kế ban đầu)**: các process nền console-subsystem (Updater/Owner/Keeper/restore watcher/pwsh) được launch không `CreateNoWindow` → tự cấp cửa sổ console riêng, sống suốt phiên → "terminal bật lên không tự đóng". Fix: `CreateNoWindow = true` tại **21 điểm launch / 9 file**:
  - `LegacyMigrationOrchestrator.cs`, `LegacyRestoreWatcher.cs` (×2), `LegacyMigrationCleanup.cs`
  - `OwnerControlClientFactory.cs` (×2), `GenerationalUpdateLauncher.cs` (×4)
  - `RouterBalancing.Updater/Program.cs` (×5), `OwnerUpdateExecutor.cs`, `SupervisedUpdateRunner.cs` (×3)
  - `GenerationProcessSupervisor.cs` (launch Keeper)
  - TDD: `ProcessLaunchWindowTests` (source-contract, đếm `new ProcessStartInfo` == `CreateNoWindow = true` từng file) **RED 9/9 → GREEN 9/9**.
  - GUI app không bị ảnh hưởng: `CreateNoWindow` bị bỏ qua với exe GUI subsystem; cửa sổ App vẫn hiện (xác minh qua smoke run + window enumerator: window `router-balancing` tồn tại).
  - `GitHubAppUpdateService.BuildUpdaterStartInfo` (luồng update, `UseShellExecute=true`) giữ nguyên — ngoài phạm vi khởi động.

### US2/US3 — Vệ sinh package + OnnxRuntime (P2)

- `Content/None Remove` cho `vite-project\**`: publish App mới 0 entry vite, 853 file (T015).
- Package guard (`publish-component-package.ps1` + `ComponentPackageTests`): từ chối `vite-project`, `node_modules`, `*onnxruntime*`, zip lồng, thiếu entry bắt buộc; yêu cầu root `router-balancing.exe` + 4 payload + updater + opencode-proxy (T017, 6/6 GREEN).
- MSBuild target loại Windows AI copy-local asset + native MSIX payload (T019, `c82626c`): test `AppPublish_WithMaui110_DoesNotIncludeWindowsAiRuntime` RED→GREEN; default publish 0 file cấm.
- Workflow size-report contract (T014, ReleaseWorkflowTests 7/7).

## 3. Kích thước candidate (T018/T020)

| Package | Bytes | So baseline 1.13.6 |
|---|---|---|
| Default MAUI 10.0.20 (không pin) | 293,090,588 | -6.05% |
| **Fair candidate (pin `MauiVersion=10.0.110`, graph bản cài 1.13.6)** | **303,798,639** (bản final, SHA `EDBE589C…`) | **-2.61%** (-8,154,217 B) |

- Người dùng **chấp nhận -2.61%** cho patch này; tối ưu runtime self-contained sâu deferred sang release khác (không cắt runtime bắt buộc để chạy theo mục 15%).
- Final package: 1,584 file / 724,407,027 B uncompressed / 1,583 manifest entries (trước fix DI+console; fix chỉ đổi nội dung DLL nên số file không đổi — bản final 303,798,639 B).
- App `FileVersion=1.13.7.0`, `ApplicationDisplayVersion=1.13.7`, `ApplicationVersion=39`; root bootstrap + App PE subsystem GUI (2).

## 4. OnnxRuntime trace (T019)

- Bản cài `D:\Program Files\Router Balancing\App` (1.13.6) chứa 3 DLL OnnxRuntime; `deps.json` trace về `Microsoft.WindowsAppSDK.ML/1.8.2197` dưới `Microsoft.WindowsAppSDK/1.8.260529003` và `Microsoft.Maui.Controls/10.0.110`.
- Nhánh hiện tại resolve MAUI 10.0.20 / WindowsAppSDK 1.7 → không phát sinh 3 DLL đó; nguy cơ tái hiện là CI unpinned workload.
- Fix: pin release graph `MauiVersion=10.0.110` + exclusion Windows AI; **guard từ chối mọi entry `*onnxruntime*`** nên SDK/workload đổi sẽ fail release chứ không âm thầm ship lại.
- Rủi ro đã chấp nhận (ruling T019): fix phụ thuộc tên asset item .NET 10 SDK + exclusion WindowsAppSDK không được Microsoft hỗ trợ chính thức cho DLL ML.

## 5. Product bug tìm thấy trong quá trình smoke (quan trọng)

### 5.1 DI `ApiMonitorStore` — Dashboard không render (fresh install luôn `RecoveryRequired`)

- Triệu chứng: mọi run fresh-install acceptance fail `RecoveryRequired` / "Dashboard readiness was not acknowledged within 00:01:00".
- Chẩn đoán (watcher in-session trên 81BG): App **render được** (window `router-balancing` + WebView2 tree đủ), Owner/Keeper đạt `HostStarting`, Owner bind `127.0.0.1:8317`, nhưng **không bao giờ tạo readiness pipe**. DB WAL của App bắt được lỗi thật: `No service for type 'RouterBalancing.Core.Engine.ApiMonitorStore' has been registered` từ `ComponentFactory.InstantiateComponent` khi render.
- Root cause: commit `67ae729` (NVIDIA hotfix, merge `6b394fe`) đổi `AddSingleton<IApiMonitorStore, ApiMonitorStore>()` → factory resolve concrete `ApiMonitorStore` **chưa đăng ký** trong container MAUI.
- Hệ quả production: mọi fresh install/update sẽ stuck `RecoveryRequired` — không chỉ test.
- Fix (TDD): `UiServiceRegistrationTests.MauiProgram_RegistersApiMonitorStoreConcrete_BeforeInterfaceFactory` RED→GREEN; thêm `AddSingleton<ApiMonitorStore>()` trước factory trong `MauiProgram.cs`.

### 5.2 Test defect: port hardcode + ngân chờ ngặt hơn product + summary che lỗi

- `publicPort = 8417` hardcode (giả định Debug của spec 003) trong khi Release bind 8317 → test đổi sang `DiscoverOwnerPortAsync` (đọc TCP listener thật của Owner dưới install root).
- Ngân chờ second/third bootstrapper 45s **nghặt hơn** timeout ACK 60s của chính bootstrapper (trái nguyên tắc "probe không ngặt hơn product" đã ghi chú trong `WaitForHealthAsync`) → nâng 90s. Run 7 fail chỉ vì VM lạnh + ngân 45s; run 8 ( ngân 90s) pass cả 3 launch.
- Summary writer dùng `appProcess.ExitCode/HasExited` trên process `GetProcessById` → ném exception khi process đã chết, **che lỗi gốc** (run 6) → helper an toàn `TryIsRunning`/`TryGetExitCode`.

## 6. Smoke acceptance trên package thật (T023)

Môi trường: `DESKTOP-81BG`, console session 5 interactive (trucn), Windows 10, WebView2 159.0.4402.78. Package: `router-balancing-1.13.7-local-win.zip` SHA-256 `EDBE589C79C676F4382CDC8CAE35EA62036DE53F4EC351D1AE967BF4C924C337`, 303,798,639 B — transfer + hash verify; test publish Debug SHA `EFE2A600…` (build kèm fix test).

| Run | Package | Kết quả | Ghi chú |
|---|---|---|---|
| A/B | 1.13.6-graph, trước fix DI | Fail `RecoveryRequired` | readiness timeout |
| 5 | fix DI | Fail | Owner kẹt `ArgumentsParsed` — VM quá tải, Avast scan lần đầu payload rebuild |
| 6 | fix DI (warm) | Bootstrap **Committed** ✓ | test fail do summary che lỗi `ExitCode` |
| 7 | + console fix | Launch 1 Committed ✓; launch 2 vượt ngân 45s | VM còn lạnh; sửa ngân 90s |
| **8** | final | **PASS** | xem dưới |

Run 8 (evidence `D:\Temp\rb-0137-smoke2\evidence-fix2\fresh-install\summary.json`):

- `state: Passed`, task exit 0, duration toàn test ~2 phút.
- 3 launch cycles `Committed` + `AppStarted` (readiness-pipe ACK sau Dashboard render): PID 13708 → 20956 → 14884 (19s/17s/13s).
- Fake request round-trip: `responseMarker=GENERATIONAL_REQUEST_OK`, `requestId=e134fe3e`.
- Dataset export: `datasetRecordCount=2`.
- Corrupted-runtime recovery (T017 phase): corrupt `owner-launch.json`/`current-generation.json`/`runtime/owner-epoch`/`ui-owner.json`/`updater-owner.json` → restart → `Committed` App PID mới (14884 ≠ 20956) → request OK thứ hai (`4fbe3e26` ≠ `e134fe3e`).
- `publicPort=8317` (Release) phát hiện đúng bằng listener thật.

## 7. Test suites

| Suite | Kết quả | Ghi chú |
|---|---|---|
| Focused T021 (trước fix cuối) | 82 passed / 0 failed / 1 skipped | skip là gate explicit |
| Full serial T022 (trước fix cuối) | 2283 total / 2238 passed / 0 failed / 45 skipped, 9m26s | skip = acceptance/manual gates |
| Focused sau fix DI + console | UiServiceRegistration 1/1; ProcessLaunchWindow 9/9; LegacyMigrationBootstrap 52/52; UpdaterShadowCleanup/GenerationProcessRegistry/OwnerUpdateExecutor/ComponentUpdateExecutor/ComponentPackage/ApiMonitorStore xanh | chạy trực tiếp các lần |
| **Full serial sau fix cuối** | **2293 total / 2245 passed / 0 failed thật / 45 skipped**, 2m50s | 3 fail trong lần chạy là flaky timing (watchdog/lock/process-retain) — cả 3 PASS khi chạy isolated; +10 test so với T022 = 2 test mới (UiServiceRegistration 1 + ProcessLaunchWindow 9) |

## 8. Giới hạn / manual gates còn mở

- Package local **không chữ ký**; test đặt release public key qua env — chưa chứng minh chuỗi ký production thật.
- Fresh interactive UI trên máy người dùng cuối, Windows logon acceptance, standard-user full matrix, real rollback acceptance: vẫn manual gates, **không đánh dấu PASS**.
- Terminal-fix: xác minh bằng source-contract + smoke run trên package rebuild; cần người dùng cài 1.13.7 để xác nhận trực quan trên máy mình.
- 81BG có Storage Sense/Avast dọn `C:\Windows\Temp` — workspace smoke phải đặt ở `D:\Temp` (đã chuyển).
- XPipe daemon treo khi exec dài — đã restart; cần `/shell/start` sau treo.
