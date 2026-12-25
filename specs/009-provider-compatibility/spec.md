# Feature Specification: Provider Compatibility

**Feature Branch**: `009-provider-compatibility`  
**Created**: 2026-12-25  
**Status**: Draft backlog — chưa phê duyệt implementation

**Input**: Người dùng muốn kiểm tra `opencode2api` còn sống và đã hỗ trợ OpenCode v2 chưa, kể cả các nhánh fork; nếu hỗ trợ v2 và dùng được thì phân tích/áp dụng vào app. Tham khảo `9router` để thêm provider Antigravity/Codex. Nếu OpenCode không dùng được thì ẩn OpenCode provider.

## Mục tiêu

- Đưa ra quyết định evidence-based về OpenCode/OpenCode2api v2.
- Khám phá provider Antigravity/Codex từ 9router nếu giấy phép và API cho phép.
- Không để provider broken chiếm vị trí trong UI khi đã chứng minh không dùng được.

## Phạm vi

### In scope

- Research repo/fork/opencode2api: activity, release, issue, API v2, auth, rate limit, license.
- Probe thực tế với fixture/an toàn, không dùng production quota nếu không cần.
- Quyết định: cập nhật sidecar/adapter, dùng fork có điều kiện, hoặc ẩn OpenCode provider.
- Research 9router cho Antigravity/Codex; thiết kế provider adapter nếu khả thi.

### Out of scope

- Đổi core load balancing.
- Thêm provider không có nguồn research rõ.
- Vi phạm ToS/license của provider.

## User Scenarios & Testing *(mandatory)*

### User Story 1 — OpenCode v2 được xác nhận hay bị loại (P1)

Người dùng chỉ thấy OpenCode hoạt động nếu đã được chứng minh; nếu không, provider được ẩn/giải thích rõ.

**Independent Test**: Probe v2 shape/fingerprint và chạy acceptance hiện có.

**Acceptance Scenarios**:

1. **Given** opencode2api v2 hoạt động, **When** chạy request free hợp lệ, **Then** response thành công hoặc lỗi quota được phân loại đúng.
2. **Given** không còn dùng được, **When** xem UI, **Then** OpenCode provider không còn gây nhầm là hỗ trợ.
3. **Given** quyết định ẩn, **When** user có cấu hình cũ, **Then** dữ liệu không bị xoá im lặng.

### User Story 2 — Antigravity/Codex được đánh giá đúng (P1)

Người dùng biết provider nào thêm được, provider nào chưa và vì chưa.

**Independent Test**: Research report + probe/adapter smoke nếu khả thi.

**Acceptance Scenarios**:

1. **Given** 9router làm tham khảo, **When** review API/auth, **Then** xác định được cơ chế request/response và giới hạn.
2. **Given** adapter khả thi, **When** smoke test, **Then** request thành công qua router balancing.
3. **Given** không khả thi, **When** ghi decision, **Then** nêu lý do và điều kiện làm lại.

### Edge Cases

- Repo fork thay đổi API shape giữa các version.
- Free tier/quota thay đổi theo region/account.
- Provider đổi auth từ API key sang OAuth/session.
- License 9router không cho phép copy code.
- Probe làm lộ secret hoặc tốn quota thật.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Release phải có research report có ngày, commit/release, license và evidence cho opencode2api/OpenCode v2.
- **FR-002**: Nếu hỗ trợ v2 và dùng được, app phải cập nhật adapter/sidecar tương ứng có test.
- **FR-003**: Nếu không dùng được, UI phải ẩn hoặc đánh dấu OpenCode provider theo decision đã duyệt, không mất cấu hình người dùng.
- **FR-004**: Antigravity/Codex phải có decision thêm/chưa thêm dựa trên research và smoke test.
- **FR-005**: Không copy code vi phạm license; chỉ học cơ chế và tự implement nếu cần.
- **FR-006**: Probe không log secret/prompt/response body.

### Key Entities

- **Provider Compatibility Report**: nguồn, version, probe, kết luận.
- **OpenCode v2 Adapter**: fingerprint/shape/sidecar hiện có nếu cập nhật.
- **Antigravity/Codex Adapter**: candidate provider integration.

## Success Criteria *(mandatory)*

- **SC-001**: OpenCode v2 có kết luận pass/fail/defer kèm evidence.
- **SC-002**: Nếu pass, acceptance request free qua app đạt hoặc lỗi quota được phân loại đúng.
- **SC-003**: Nếu fail, không còn đường dẫn UI hứa hẹn hỗ trợ OpenCode.
- **SC-004**: Antigravity/Codex có quyết định riêng, không mix vào OpenCode fix.

## Assumptions

- “Antigramvit” trong yêu cầu là Antigravity; tên chính thức sẽ chốt khi research.
- 9router là reference cơ chế, không mặc định dependency.
- Không dùng tài khoản/quota thật để probe nếu có fixture an toàn tương đương.