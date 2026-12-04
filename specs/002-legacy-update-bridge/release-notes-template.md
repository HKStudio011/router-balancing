# Legacy Update Bridge `[BRIDGE_TAG]`

Đây là **bridge release duy nhất** hỗ trợ auto-update trực tiếp từ released `v1.12.4` sang generational runtime. Cùng asset cũng hoạt động từ `v1.13.1`.

## Trước khi cập nhật

- ZIP lớn hơn 500 MB vì chứa outer generation và nested migration package.
- Chỉ `v1.12.4` được chứng nhận. Không hỗ trợ `v1.12.0`–`v1.12.3`.
- Migration từ `v1.12.4` được phép một planned disconnect; update từ `v1.13.1` giữ handoff semantics hiện có.
- Không cam kết exactly-once sau crash/reboot/Socket Owner failure.

## Khi bridge không còn là latest

Các release sau quay lại generation-only package. Người còn ở `v1.12.4` **không được dùng latest generation-only package**. Hãy tải đúng bridge release tại:

`https://github.com/HKStudio011/router-balancing/releases/tag/[BRIDGE_TAG]`

Rồi làm theo `docs/update/v1.12.4-manual-migration.md` để chạy migration thủ công.

## Recovery

- Automatic rollback chỉ bảo đảm sau khi bootstrapper start được.
- Nếu bootstrapper không start được, chạy `LegacyRecovery.cmd` trong install root để khôi phục `v1.12.4` theo released hashes.
- Lỗi sau commit giữ Owner/generation và báo `RecoveryRequired`; lần mở sau stable launcher retry.

## Verification evidence

- [ ] Full .NET suite và Windows/Go checks.
- [ ] Released `v1.12.4` → `<release>-legacy`: Committed + stable second launch.
- [ ] Shipped `v1.13.1` → `<release>`: Committed + handoff continuity.
- [ ] Nested tamper, Owner failure, restore failure, post-commit retry và manual recovery.
- [ ] Outer/nested signatures, manifest hashes và provenance.
- [ ] Manual fallback từ direct bridge link.

Chỉ publish sau khi mọi mục có evidence trong `specs/002-legacy-update-bridge/verification.md`.
