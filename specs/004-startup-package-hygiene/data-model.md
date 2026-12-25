# Data Model: Startup và Vệ Sinh Package

**Feature**: 004-startup-package-hygiene  
**Date**: 2026-12-25

Phạm vi này không thêm SQLite table hoặc thay đổi EF migration. Dữ liệu làm việc là metadata khởi động và inventory package tồn tại trên file system/registry trong quá trình build, đóng gói và chạy.

## 1. Root Entry Point

Đại diện cho file thực thi ở thư mục gốc package mà người dùng gọi là “fast start”.

| Trường | Ý nghĩa | Quy tắc |
|---|---|---|
| `Path` | Đường dẫn tuyệt đối tới root executable | Phải tồn tại trong package cuối |
| `ReleaseId` | Identity release khớp `bundle.json` | Không được trống; phải khớp package |
| `Subsystem` |loại cửa sổ mà Windows cấp khi thực thi | Root entry point không được là console subsystem trong đường khởi động thông thường |
| `IconPath` | File icon gắn vào executable | Phải là icon Router Balancing hiện có |
| `StartArguments` | Tham số điều phối nội bộ | Giữ tương thích `--restore` và tham số hiện có |

Ràng buộc:

- Root entry point phải khởi động được App từ package đã giải nén mà không cần script launcher trung gian.
- Thay đổi subsystem không được làm mất exit code, log file hoặc recovery outcome.
- Icon là thuộc tính của executable; không phụ thuộc cache icon đã được người dùng làm mới.

## 2. Startup Registration Entry

Đại diện cho entry khởi động cùng Windows.

| Trường | Ý nghĩa | Quy tắc |
|---|---|---|
| `TargetPath` | Đường dẫn registry trỏ tới | Ưu tiên root entry point hiện tồn tại; chỉ fallback layout cũ khi bắt buộc |
| `IconSource` | Nguồn icon Windows hiển thị | Suy ra từ target executable/shortcut, không lưu chuỗi riêng |
| `Enabled` | Trạng thái setting | Khớp `StartWithWindows` |
| `LastSyncedUtc` | Thời điểm đồng bộ gần nhất | Best-effort diagnostic, không phải quyết định correctness |

Ràng buộc:

- Update đổi đường dẫn phải làm target cũ không còn được coi là hợp lệ.
- Đồng bộ registry không được tạo terminal window mới.
- Không tự tạo shortcut nếu package chưa cung cấp root entry point hợp lệ.

## 3. Package Inventory

Danh sách file/thư mục có trong package cuối, được build lại từ staging trước khi ghi manifest.

| Trường | Ý nghĩa | Quy tắc |
|---|---|---|
| `RelativePath` | Đường dẫn tương đối chuẩn hóa trong package | Dùng `/`, không chứa traversal |
| `Length` | Số byte | Không âm |
| `SHA256` | Hash nội dung | Chỉ tính sau khi sign xong binary cần hash |
| `Component` | `App`, `Owner`, `Keeper`, `Root` hoặc package metadata | Phải khớp layout hiện có |

Ràng buộc:

- Inventory là nguồn cho forbidden/required guard và size report.
- Manifest hash phải khớp disk sau khi mọi transform/sign kết thúc.
- Không được ghi inventory từ payload tạm nếu package cuối đã đổi.

## 4. Package Hygiene Rule

Quy tắc kiểm tra package cuối.

| Trường | Ý nghĩa | Ví dụ |
|---|---|---|
| `Kind` | `Forbidden` hoặc `Required` | — |
| `Pattern` | Đường dẫn/thư mục/file được phép hoặc bắt buộc | `vite-project/**`, `*onnxruntime*` |
| `Reason` | Lý do giữ rule | Development asset không dùng khi chạy |
| `Severity` | Luôn làm package fail | Không có cảnh báo-only trong release gate |

Ràng buộc:

- Forbidden wins over Required khi cùng một đường match cả hai.
- Rule phải kiểm tra cả cây package cuối, không chỉ App publish output.
- vi phạm phải in đường dẫn vi phạm và reason.

Danh sách khởi điểm:

- **Forbidden**: `vite-project/**`, `node_modules/**`, `Generations/**`, `LegacyMigration/**`, `LegacyBackup/**`, `*.zip` nested, file/thư mục khớp `*onnxruntime*`; người dùng xác nhận có 3 DLL cần trace/exemption riêng nếu được giữ.
- **Required**: `router-balancing.exe`, `router-balancing.runtimeconfig.json`, `hostfxr.dll`, `bundle.json`, `component-manifest.json`, `App/router-balancing.exe`, `App/RouterBalancing.Updater.exe`, `Keeper/RouterBalancing.Keeper.exe`, `Owner/RouterBalancing.SocketOwner.exe`, sidecar và WebView runtime hiện có trong payload hợp lệ.

## 5. Package Size Evidence

Số đo dùng để quyết định release, không phải cấu hình runtime.

| Trường | Ý nghĩa |
|---|---|
| `BaselineReleaseId` | `1.13.6` |
| `BaselineZipBytes` | `311952856` |
| `CandidateZipBytes` | Số đo ZIP thật sau khi đóng gói |
| `CandidateUncompressedBytes` | Tổng payload giải nén |
| `FileCount` | Số file package |
| `ManifestEntryCount` | Số entry trong bundle/manifest |
| `LargestComponents` | App/Owner/Keeper/Root và dung lượng từng phần |
| `RemovedArtifacts` | Danh sách file/thư viện đã loại bỏ và lý do |
| `Decision` | Đạt, hoặc không đạt kèm lý do được duyệt |

Ràng buộc:

- Chỉ ZIP và package cuối được dùng để tuyên bố giảm dung lượng.
- Số đo local từng component là evidence audit, không thay số chính thức.
- Nếu mục tiêu 15% không đạt, release phải có quyết định ghi rõ trước khi phát hành.

## 6. Startup Diagnostic

Kênh thay thế thông tin terminal khi root entry point chạy headless.

| Trường | Ý nghĩa |
|---|---|
| `Phase` | Giai đoạn khởi động/recovery/migration |
| `TimestampUtc` | Thời điểm sự kiện |
| `Outcome` | Started/Ready/Failed/RolledBack/RecoveryRequired |
| `Details` | Thông tin đã redact, không chứa secret/prompt |
| `VisibleChannel` | MessageBox, file log hoặc update progress |

Ràng buộc:

- Log hiện có tiếp tục là nguồn chẩn đoán chính.
- Lỗi trước khi App ready phải có kênh nhìn được hoặc file diagnostic rõ đường dẫn.
- Không ghi API key, prompt, response body hoặc signing key.