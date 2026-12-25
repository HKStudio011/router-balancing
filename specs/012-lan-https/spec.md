# Feature Specification: HTTPS cho LAN

**Feature Branch**: `012-lan-https`  
**Created**: 2026-12-25  
**Status**: Draft backlog — chưa phê duyệt implementation

**Input**: Người dùng muốn triển khai HTTPS cho LAN.

## Mục tiêu

- Cho phép client trong LAN gọi proxy qua HTTPS mà không gặp lỗi certificate mặc định.
- Giữ LAN access hiện có có thể bật/tắt và port cấu hình được.
- Cung cấp cách tạo/cài certificate và thu hồi rõ ràng.

## Phạm vi

### In scope

- Kestrel HTTPS binding cho LAN.
- Certificate: development/self-signed, user-provided hoặc CA nội bộ nếu chọn.
- UI/hướng dẫn cài trust root/certificate.
- Firewall/profile và hành vi khi certificate hết hạn/sai.
- HTTP chuyển hướng hay song song.

### Out of scope

- Public internet reverse proxy.
- Auto CA/ACME mặc định.
- Mutual TLS trừ khi người dùng yêu cầu.

## User Scenarios & Testing *(mandatory)*

### User Story 1 — Client trong LAN dùng HTTPS (P1)

Thiết bị trong LAN tin cậy certificate và gọi được API qua HTTPS.

**Independent Test**: Bật LAN + HTTPS, mở từ máy khác trong cùng LAN, kiểm tra certificate và request.

**Acceptance Scenarios**:

1. **Given** certificate hợp lệ, **When** client gọi HTTPS, **Then** request thành công không warning.
2. **Given** certificate chưa tin cậy, **Then** app/hướng dẫn cho biết cách cài trust có kiểm soát.
3. **Given** tắt LAN, **Then** listener không exposure ra ngoài mặc định.

### User Story 2 — Vòng đời certificate (P1)

Người dùng biết certificate nào đang dùng, hết hạn khi nào và thay thế thế nào.

**Independent Test**: Xem status, thay certificate hết hạn/hỏng.

**Acceptance Scenarios**:

1. **Given** app đang chạy, **When** xem settings/status, **Then** thấy source/host/hết hạn của certificate.
2. **Given** certificate hỏng, **Then** app báo lỗi rõ và fallback policy đã chốt.
3. **Given** update/restart, **Then** certificate không bị mất hoặc tự thay bí ẩn.

### Edge Cases

- Port bị chiếm.
- Machine name/IP thay đổi.
- Certificate SAN không khớp.
- Windows firewall hỏi quyền.
- Client cũ không có SNI/certificate pinning.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Hệ thống phải hỗ trợ HTTPS khi LAN access bật, mà không làm hỏng HTTP hiện có cho tới khi policy chuyển đổi được chốt.
- **FR-002**: Certificate phải có vòng đời xem/thay/thu hồi rõ.
- **FR-003**: UI/hướng dẫn phải nói rõ mức trust và rủi ro.
- **FR-004**: Lỗi certificate phải được log redact và báo actionably.
- **FR-005**: Không tự cài trust root vào máy mà không có hành động/đồng ý rõ.

### Key Entities

- **Https Binding**: port, certificate, bind address.
- **Certificate Metadata**: source, subject, SAN, expiry, trust state.
- **LAN Policy**: bật/tắt, HTTP/HTTPS song song hay redirect.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: Client trong LAN gọi HTTPS thành công với certificate đã trust.
- **SC-002**: 0 trust root được cài mà không có hành động rõ ràng của người dùng.
- **SC-003**: Certificate hết hạn/hỏng cho lỗi và hướng dẫn xử lý.
- **SC-004**: Tắt LAN không còn listener exposure ngoài dự kiến.

## Assumptions

- Windows-first đồng hành với app hiện tại.
- Chưa có yêu cầu public CA/ACME.
- “HTTPS cho LAN” không tự động đồng nghĩa tắt HTTP; cần chốt transition policy.