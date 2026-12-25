# Feature Specification: Proxy và Quota Resilience

**Feature Branch**: `010-proxy-quota-resilience`  
**Created**: 2026-12-25  
**Status**: Draft backlog — chưa phê duyệt implementation

**Input**: Người dùng muốn cải tiến proxy để hỗ trợ nhiều hơn, ví dụ HTTPS, SOCKS5, TLS; thêm setting timeout để gọi lại account khi bị rate limit, mặc định 60 giây, 0 là tắt; và thêm công cụ theo dõi quota.

## Mục tiêu

- Mở rộng loại proxy outbound mà app hỗ trợ một cách có kiểm soát.
- Cho phép cấu hình thời gian chờ/tránh account bị rate limit, với semantics rõ.
- Cung cấp cái nhìn quota/current limit thay vì chỉ suy ra từ lỗi.

## Phạm vi

### In scope

- Audit hỗ trợ proxy hiện tại: HTTP/HTTPS/SOCKS? credential? TLS?
- Hỗ trợ proxy theo ma trận: HTTP CONNECT, HTTPS, SOCKS5, username/password, TLS/ certificate nếu cần.
- Setting retry/cooldown account khi rate limit: mặc định 60 giây, 0 tắt.
- Công cụ theo dõi quota: provider/account limit, usage, reset time, trạng thái block hiện có.

### Out of scope

- Đổi thuật toán cân bằng tải tổng thể.
- Proxy inbound cho client.
- Tự vượt qua rate limit của provider.

## User Scenarios & Testing *(mandatory)*

### User Story 1 — Chọn đúng loại proxy (P1)

Người dùng cấu hình proxy HTTPS hoặc SOCKS5 và request đi qua đúng tunnel/protocol.

**Independent Test**: Chạy proxy stub/fixture và kiểm tra protocol, auth, failure classification.

**Acceptance Scenarios**:

1. **Given** SOCKS5 proxy, **When** gửi request, **Then** kết nối qua SOCKS5 hoặc lỗi rõ nếu không hỗ trợ.
2. **Given** proxy cần auth, **When** credential đúng/sai, **Then** hành vi và log không lộ secret.
3. **Given** proxy chết, **Then** cooldown/failover hiện có không regress.

### User Story 2 — Rate limit có thời gian chờ cấu hình (P1)

Người dùng đặt timeout gọi lại account khi bị rate limit; mặc định 60 giây, 0 là tắt.

**Independent Test**: Fake provider trả 429/Retry-After và kiểm tra account khi nào được thử lại.

**Acceptance Scenarios**:

1. **Given** setting mặc định, **When** account bị rate limit, **Then** account được tránh trong 60 giây nếu upstream không nói khác.
2. **Given** setting 0, **When** bị rate limit, **Then** không tạo cooldown mới theo setting này; hành vi failover hiện có vẫn được giữ và ghi rõ.
3. **Given** upstream có Retry-After, **Then** precedence giữa header và setting phải được spec chốt.

### User Story 3 — Theo dõi quota (P2)

Người dùng thấy account/provider nào sắp hết hoặc đang bị block và khi nào reset.

**Independent Test**: Seed usage/limit/quota state và kiểm tra UI/tool.

**Acceptance Scenarios**:

1. **Given** account có limit, **When** mở công cụ quota, **Then** thấy usage hiện tại và thời gian reset nếu có.
2. **Given** provider đang blocked, **Then** trạng thái và lý do hiển thị rõ.
3. **Given** không có quota upstream, **Then** hiển thị “không có dữ liệu”, không đoán số.

### Edge Cases

- Proxy chỉ hỗ trợ HTTP CONNECT với TLS in-band.
- SOCKS5 không có auth hoặc chỉ username/password.
- Retry-After mâu thuẫn với setting.
- Quota reset theo UTC hay local.
- Account bị thay đổi giữa cooldown.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Hệ thống phải tài liệu hóa ma trận proxy hỗ trợ trước/sau thay đổi.
- **FR-002**: Proxy mới phải đi qua cùng selection/assignment/failover hiện có.
- **FR-003**: Credential proxy không được log hoặc ghi vào diagnostic không mã hóa ngoài store hiện có.
- **FR-004**: Rate-limit account timeout phải cấu hình được, mặc định 60 giây, 0 tắt theo semantics đã chốt.
- **FR-005** Priority giữa `Retry-After`, quota gate hiện có và setting mới phải xác định.
- **FR-006**: Công cụ quota phải phân biệt dữ liệu upstream thật và suy diễn từ usage local.
- **FR-007**: Không tự động vượt rate limit hoặc đổi identity để né giới hạn.

### Key Entities

- **Outbound Proxy**: scheme, host, port, credential, TLS/certificate metadata.
- **Rate Limit Policy**: scope account/provider, cooldown, precedence.
- **Quota Snapshot**: limit, usage, reset, source, confidence.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: 100% loại proxy được hỗ trợ có integration test thành công/failure rõ.
- **SC-002**: Setting mặc định 60s và 0 tắt hoạt động đúng trong test.
- **SC-003**: Không secret xuất hiện trong log khi proxy lỗi.
- **SC-004**: Quota tool hiển thị đúng source và không giả dữ liệu thiếu.

## Assumptions

- “TLS” trong yêu cầu có thể chỉ HTTPS proxy hoặc client certificate; cần clarify trước implementation.
- “Gọi lại ac” được hiểu là account provider, không phải client key.
- Hiện có `ProviderQuotaGate` và `UsageDaily` là nền để mở rộng, không thay bằng hệ thống mới.