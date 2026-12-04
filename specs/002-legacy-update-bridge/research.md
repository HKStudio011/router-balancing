# Phase 0 Research: Legacy Update Bridge

## R1 — Released updater quyết định package contract

**Decision:** Bridge phải dùng dual-format outer package; không thể chỉnh updater `v1.12.4` đã phát hành.

**Rationale:** Source tại tag `v1.12.4` chỉ gọi legacy `InstallUpdateAsync`. Updater kiểm tra root `router-balancing.runtimeconfig.json` và `hostfxr.dll`, sau đó copy toàn bộ ZIP và launch root EXE. Released-binary reproduction với `v1.13.1` cho exit 1 và target không đổi.

**Alternatives considered:** Generation-only ZIP bị legacy updater từ chối; flat ZIP thiếu Owner/launch migration không đạt runtime mới.

## R2 — Root bootstrapper không được ghi đè legacy managed assemblies

**Decision:** Dùng .NET 10 self-contained single-file console với `AssemblyName=router-balancing`; bổ sung runtimeconfig tối thiểu và `hostfxr.dll` vào package root.

**Rationale:** Single-file tránh copy `RouterBalancing.*.dll` và `router-balancing.dll` lên installation cũ, giữ khả năng khôi phục `v1.12.4` bằng một tập entrypoint/runtime files nhỏ.

**Probe evidence (2026-12-02):**

- Publish probe `net10.0/win-x64`, `PublishSingleFile=true`, `IncludeNativeLibrariesForSelfExtract=true` chỉ sinh `router-balancing.exe` (~73.5 MB) và PDB.
- Single-file publish không tự sinh runtimeconfig/hostfxr, nên packaging phải thêm chúng tường minh.
- Runtimeconfig tối thiểu có `includedFrameworks=[Microsoft.NETCore.App]` và `hostfxr.dll` từ released payload; probe EXE vẫn in `bootstrap-probe-ok`, exit 0.
- Root contract của legacy `VerifySelfContained` đạt mà không có managed DLLs bổ sung.
- Production project chỉ đặt `SelfContained=true` cho Release; Debug đặt `false` vì non-self-contained xUnit host không thể reference một self-contained executable (NETSDK1151).

**Alternatives considered:** Full framework-dependent/self-contained non-single-file publish ghi đè nhiều legacy assemblies và làm rollback phức tạp/không đáng tin.

## R3 — Cùng asset phải qua được hai validators

**Decision:** Outer manifest bao phủ mọi migration files; nested package là generation bundle độc lập với identity `<release>-legacy`.

**Rationale:** Current loader hash từng manifest file và từ chối unmanifested payload. Outer phải chứa App/Keeper/Owner cho `v1.13.1`; nested package được `v1.12.4` bootstrapper dùng. Hai identity tránh cùng `Generations/<id>` có hai package hash.

**Alternatives considered:** Cùng identity cho outer/nested vi phạm immutability. Bỏ outer App/Keeper/Owner làm `v1.13.1` từ chối asset.

## R4 — Rollback chỉ có thể bảo đảm sau khi bootstrapper nhận quyền điều khiển

**Decision:** Pre-commit rollback dùng restore watcher sau khi bootstrapper exit; trước bootstrapper dùng `LegacyRecovery.cmd` thủ công.

**Rationale:** Legacy updater copy payload rồi mới `Process.Start`. Nếu start thất bại, không có bootstrapper code nào chạy để tự restore. Legacy updater cũng xóa `.bak` ngay sau launch thành công nên không được dựa vào race với backup đó.

**Alternatives considered:** Chờ/copy `.bak` khi bootstrapper start là race; chỉnh legacy updater đã released là không thể.

## R5 — Commit và post-commit failure

**Decision:** Commit tại Owner/Keeper healthy + committed launch metadata. Sau commit, lỗi App launch/outcome giữ generation/Owner, trả `RecoveryRequired`; stable launcher retry ở lần start sau.

**Rationale:** Sau `--migrate-legacy` thành công, bootstrapper không còn cleanup authority/PID handle hợp lệ để rollback an toàn. Không được giết Owner đang healthy hay xóa committed state.

**Alternatives considered:** Rollback sau commit cần protocol cleanup mới và có thể làm mất trạng thái đã được Owner xác nhận; không cần thiết cho retryable UI launch failure.

## R6 — Root entrypoint phải là stable launcher

**Decision:** Bootstrapper kiểm tra committed launch record trước; record hợp lệ được chain-load, record invalid báo lỗi, không tự migrate lại.

**Rationale:** Shortcut/startup cũ vẫn trỏ root EXE. Chạy lại migration có thể tạo duplicate generation hoặc can thiệp Owner healthy.

## R7 — Chính sách một bridge release

**Decision:** Chỉ bridge release dùng dual-format. Release sau quay lại generation-only; bridge release và tài liệu phải giữ manual fallback bằng đúng bridge asset.

**Rationale:** Người dùng chọn giới hạn này để tránh chi phí package lớn vĩnh viễn. Late `v1.12.4` không thể dùng latest generation-only nên manual link/instructions là bắt buộc.

## R8 — Verification phải dùng released binaries

**Decision:** Acceptance bắt buộc có released `v1.12.4` và shipped `v1.13.1`, temp APPDATA/LOCALAPPDATA/state directories và exact PID cleanup.

**Rationale:** In-process fixtures không phát hiện flat-vs-generation incompatibility và legacy overwrite/launch behavior. Production AppData và provider quota không được dùng.

## Không còn NEEDS CLARIFICATION

Phạm vi nguồn (`v1.12.4`), một bridge release, recovery boundary, commit semantics và stable launcher đều đã được chốt.
