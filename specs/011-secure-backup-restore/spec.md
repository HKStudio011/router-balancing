# Feature Specification: Secure Backup và Restore

**Feature Branch**: `011-secure-backup-restore`  
**Created**: 2026-12-25  
**Status**: Draft backlog — chưa phê duyệt implementation; liên quan issue #78

**Input**: Người dùng muốn import/export database; thao tác cần xác thực, ví dụ trên Windows gọi xác thực mã pin đăng nhập; file JSON export được đặt mật khẩu mã hóa; import dùng mật khẩu giải mã tương ứng.

## Mục tiêu

- Cho phép sao chép/khôi phục cấu hình và dữ liệu cần thiết giữa máy/cài đặt mới.
- Bảo vệ file backup bằng mật khẩu và xác thực nền tảng trước thao tác nhạy cảm.
- Xử lý rõ secret DPAPI không portability giữa máy/user.

## Phạm vi

### In scope

- Export database/dữ liệu cấu hình ra JSON có mã hóa.
- Import JSON có mã hóa với kiểm tra integrity/schema/version.
- Xác thực trước export/import; Windows Hello/PIN nếu khả dụng, fallback password theo decision.
- Tài liệu về những gì được/không được export, đặc biệt API key DPAPI.

### Out of scope

- Đồng bộ cloud tự động.
- Migration schema phá vỡ.
- Sao chép runtime/Owner state.
- Lưu mật khẩu backup trong app.

## User Scenarios & Testing *(mandatory)*

### User Story 1 — Export an toàn (P1)

Người dùng tạo file backup có mã hóa và biết chính xác chứa gì.

**Independent Test**: Export trên máy A, kiểm tra file không đọc được plaintext, import lại vào máy/test environment.

**Acceptance Scenarios**:

1. **Given** người dùng xác thực, **When** export, **Then** tạo file JSON đã mã hóa kèm version/checksum.
2. **Given** chưa xác thực, **When** export, **Then** không tạo file.
3. **Given** export chứa secret, **Then** phải có chính sách rõ: loại secret, tái mã hóa bằng mật khẩu, hoặc cảnh báo không thể dùng sang máy khác.

### User Story 2 — Import có kiểm soát (P1)

Người dùng khôi phục backup vào app mới mà không ghi đè im lặng hoặc làm hỏng DB hiện tại.

**Independent Test**: Import vào DB sạch và DB có dữ liệu; sai mật khẩu; sai version; file hỏng.

**Acceptance Scenarios**:

1. **Given** đúng mật khẩu/version, **When** import, **Then** dữ liệu được khôi phục hoặc merge theo policy đã chốt.
2. **Given** sai mật khẩu, **When** import, **Then** báo lỗi rõ và không thay đổi DB.
3. **Given** DB hiện tại có dữ liệu, **When** import, **Then** có xác nhận/backup hiện tại hoặc conflict policy rõ.

### User Story 3 — Xác thực nền tảng (P2)

Trên Windows, app gọi xác thực PIN/Windows Hello như một lớp bảo vệ thao tác.

**Independent Test**: Chạy trên máy có Windows Hello và máy không có; kiểm tra fallback/authority.

**Acceptance Scenarios**:

1. **Given** Windows Hello khả dụng, **When** thực hiện thao tác, **Then** app yêu cầu xác thực trước khi đọc/ghi backup.
2. **Given** người dùng hủy xác thực, **Then** thao tác dừng.
3. **Given** nền tảng không hỗ trợ, **Then** dùng policy đã chốt thay vì fail im lặng.

### Edge Cases

- Mật khẩu yếu hoặc không nhớ.
- File bị đổi tên/nén.
- Export từ version mới hơn app cũ.
- Secret DPAPI không giải được trên máy mới.
- Import khi app đang phục vụ request.
- Disk đầy giữa lúc ghi.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Export phải là file JSON đã mã hóa, có version và checksum/integrity.
- **FR-002**: Import phải giải mã bằng mật khẩu và từ chối file sai mật khẩu/hỏng/version không hỗ trợ.
- **FR-003**: Thao tác phải đi qua xác thực nền tảng hoặc fallback policy đã duyệt.
- **FR-004**: App không được lưu mật khẩu backup.
- **FR-005**: Chính sách secret phải được tài liệu hóa và UI cảnh báo rõ.
- **FR-006**: Import không được làm corruption DB hiện tại; phải có chiến lược ghi atomic/backup.
- **FR-007**: Log không chứa mật khẩu, plaintext secret hoặc nội dung backup nhạy cảm.

### Key Entities

- **Backup File**: format, version, salt, KDF, cipher, checksum, payload.
- **Backup Policy**: những bảng/dữ liệu được export, secret handling.
- **Authentication Result**: platform identity, cancel/failure.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: 0 byte plaintext của backup lộ ra khi file ở dạng export.
- **SC-002**: 100% file sai mật khẩu/hỏng bị từ chối mà không đổi DB.
- **SC-003**: Round-trip export/import giữ đúng dữ liệu đã cam kết.
- **SC-004**: Secret DPAPI không được tuyên bố là portability giữa máy nếu chưa có cơ chế chuyển khóa an toàn.

## Assumptions

- Windows PIN/Hello là xác thực thiết bị, không mặc định là key material; nếu cần khóa từ sinh trắc học/PIN phải dùng cơ chế platform có chứng cứ.
- Mật khẩu backup nên dẫn xuất bằng KDF chuẩn và cipher được audit, không tự chế format.
- Issue #78 cần được đối chiếu nội dung gốc trước khi chốt phạm vi.