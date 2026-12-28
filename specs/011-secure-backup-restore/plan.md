# Implementation Plan: Secure Backup và Restore

**Branch**: `011-secure-backup-restore` | **Date**: 2026-12-25 | **Spec**: [spec.md](spec.md)

**Dependency**: nên làm sau khi data model/observability ổn định; đọc issue #78 trước khi clarify.

## Summary

Thiết kế backup format chuẩn, dùng crypto có audit và xác thực nền tảng như lớp bảo vệ thao tác. Không tự chế cryptography nếu platform/.NET có cách chuẩn.

## Technical Context

**Current storage**: SQLite `router-balancing.db`, AppSettings, dataset/log files; secret provider dùng DPAPI CurrentUser.

**Platform auth**: Windows Hello/Biometrics API có thể xác thực người dùng nhưng PIN không mặc định exposure key; cần research cơ chế đúng.

**Crypto options**: ASP.NET Data Protection, DPAPI, AES-GCP với KDF từ password; không tự invent crypto.

**Testing**: crypto round-trip, tamper, wrong password, version, import atomicity, platform auth fake.

## Approach

1. **Read issue #78** và inventory dữ liệu cần backup/không backup.
2. **Secret decision**: vì DPAPI không portability, chọn một trong:
   - loại secret khỏi backup và yêu cầu nhập lại;
   - tái mã hóa secret bằng password-based encryption trong backup;
   - không hỗ trợ secret chuyển máy.
3. **Format**: JSON envelope có version, KDF, cipher, nonce, checksum; payload là dữ liệu đã serialize.
4. **Crypto**: ưu tiên chuẩn có sẵn/audit; tránh custom protocol.
5. **Auth**: Windows Hello như confirmation; fallback policy nếu platform không hỗ trợ.
6. **Import safety**: validate trước ghi; backup DB hiện tại hoặc transaction/atomic replace; chặn khi update/request nhạy cảm nếu cần.
7. **UI**: wizard export/import, giải thích secret, xác nhận ghi đè.
8. **Test**: negative crypto tests và integration restore.

## Files likely affected

```text
src/RouterBalancing.Core/Backup/          # project/namespace mới nếu cần
src/RouterBalancing.Core/Storage/
router-balancing/Components/Pages/SettingsPanel.razor
router-balancing/Services/
router-balancing/Platforms/Windows/       # Windows Hello nếu dùng
router balancing test/Backup/
```

## Phases

1. Read issue #78 + data inventory.
2. Decision secret/crypto/auth với người dùng.
3. RED format/crypto tests.
4. Export implementation.
5. Import/atomic restore.
6. Platform auth UI.
7. Security review và full test.

## Open questions before implementation

- Backup chỉ cấu hình hay cả log/dataset/usage?
- Secret được loại, tái mã hóa, hay từ chối chuyển máy?
- Merge hay replace khi import vào DB có dữ liệu?
- Windows Hello bắt buộc hay chỉ xác thực thêm?
- Có cần recovery key/thoát khỏi backup mất mật khẩu không?

## Risks

- Self-invented crypto có thể false security.
- Windows Hello có thể không phải KMS như người dùng nghĩ.
- Import ghi đè có thể mất dữ liệu.
- Backup chứa prompt/response nếu export dataset sai phạm vi.

## Dependencies

- Nên có schema ổn định sau các release observability.
- Security review bắt buộc.