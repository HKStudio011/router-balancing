# Router Balancing v1.13.7 — Prerelease local candidate

Bản vá prerelease từ `v1.13.6`, phục vụ manual acceptance. **Chưa promote, chưa ký, chưa phát hành GitHub** — package hiện tại là bản local (`1.13.7-local`, không chữ ký).

## Đã sửa

- **Không còn terminal bật lên khi khởi động từ root entry point** (user-reported): root bootstrap đã là WinExe từ trước, nhưng các process nền console-subsystem (Updater, Owner, Keeper, restore watcher, pwsh helpers) được start không chặn tạo cửa sổ nên mỗi con mở một cửa sổ console riêng và tồn tại suốt phiên. Giờ toàn bộ 21 điểm launch runtime nền đặt `CreateNoWindow = true` — khởi động không cấp cửa sổ console nào; cửa sổ App (GUI) không bị ảnh hưởng.
- **Dashboard không render được → fresh install/update luôn `RecoveryRequired`** (product bug): commit `67ae729` (NVIDIA hotfix) đổi registration DI `IApiMonitorStore` thành factory resolve concrete `ApiMonitorStore` chưa được đăng ký → render `ApiMonitorPanel` ném `No service for type 'ApiMonitorStore'` → readiness ACK không bao giờ gửi. Đã đăng ký lại concrete `ApiMonitorStore` trước factory.
- Package gọn hơn: loại `vite-project` (static web asset dev) và runtime Windows AI (`WindowsAppSDK.ML`/OnnxRuntime) khỏi payload.

## Kích thước

- ZIP candidate `1.13.7-local`: **303,798,639 bytes**, SHA-256 `EDBE589C79C676F4382CDC8CAE35EA62036DE53F4EC351D1AE967BF4C924C337`.
- Baseline `v1.13.6`: 311,952,856 bytes → **-8,154,217 bytes (-2.61%)**, dưới mục tiêu stretch 15% (người dùng đã chấp nhận -2.61% cho patch này; tối ưu runtime sâu deferred).
- App `FileVersion=1.13.7.0`; root bootstrap PE subsystem GUI (2); App PE subsystem GUI (2).

## Thành phần loại bỏ / OnnxRuntime trace

- `vite-project/package.json`, `package-lock.json`, `tsconfig.json`: static web asset dev không cần trong publish — đã remove khỏi copy items; package guard từ chối mọi entry `vite-project`/`node_modules`.
- OnnxRuntime: bản cài `1.13.6` chứa 3 DLL trace về `Microsoft.WindowsAppSDK.ML/1.8.2197` (dưới `Microsoft.WindowsAppSDK/1.8.260529003` và `Microsoft.Maui.Controls/10.0.110`). Nhánh này resolve MAUI 10.0.20 / WindowsAppSDK 1.7 và không phát sinh các DLL đó; candidate pin graph `MauiVersion=10.0.110` + MSBuild target loại Windows AI copy-local asset. Package guard từ chối mọi entry `*onnxruntime*`. Rủi ro bảo trì: fix phụ thuộc tên asset item của .NET 10 SDK và một exclusion WindowsAppSDK mà Microsoft không hỗ trợ chính thức cho DLL ML — nếu SDK/workload đổi, guard sẽ fail release thay vì âm thầm ship lại.

## Kiểm chứng

- **Fresh-install acceptance (T023) PASS run 8 trên `DESKTOP-81BG`** interactive session, với package thật: 3 launch cycles `Committed` (readiness-pipe ACK sau Dashboard render), fake request round-trip `GENERATIONAL_REQUEST_OK`, dataset records=2, corrupted-runtime recovery cho App PID mới + request OK thứ hai.
- Focused suite sau fix DI + console-window: `UiServiceRegistrationTests` 1/1, `ProcessLaunchWindowTests` 9/9, `LegacyMigrationBootstrapTests` 52/52, `UpdaterShadowCleanupTests`, `GenerationProcessRegistryTests`, `OwnerUpdateExecutorTests`, `ComponentUpdateExecutorTests`, `ComponentPackageTests`, `ApiMonitorStoreTests` — tất cả xanh.
- Full serial suite: xem `verification.md` (chạy lại sau các fix cuối).

## GitHub release asset

- Chưa có. Release thật (ký ECDSA, `.sig`, `SHA256SUMS.txt`, GitHub asset, provenance) là bước promote riêng — không thực hiện trong phạm vi này.

## Giới hạn

- Package local không chữ ký; test đặt release public key qua env nên chưa chứng minh được chuỗi ký production.
- Fresh interactive UI trên máy người dùng cuối, Windows logon, standard-user full matrix và real rollback acceptance vẫn là manual gates — không đánh dấu PASS.
- Terminal-fix xác minh bằng source-contract test + smoke run trên package rebuild; chưa có bằng chứng trực quan trên máy người dùng (cần cài 1.13.7 để xác nhận).
