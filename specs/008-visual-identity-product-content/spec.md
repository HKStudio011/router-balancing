# Feature Specification: Visual Identity và Product Content

**Feature Branch**: `008-visual-identity-product-content`  
**Created**: 2026-12-25  
**Status**: Draft backlog — chưa phê duyệt implementation

**Input**: Người dùng muốn tham khảo `https://github.com/unslothai/unsloth` để cải tiến giao diện, nhất là phong cách hiển thị, giao diện kính và hình nền; đồng thời thêm trang About với User Manual, User Guide và Documentation (issue #54), cùng chức năng What’s New.

## Mục tiêu

- Định hình visual identity riêng lấy cảm hứng từ cách Unsloth trình bày sản phẩm, không sao chép thương hiệu/mã nguồn khi giấy phép không cho phép.
- Cung cấp điểm truy cập thống nhất vào tài liệu người dùng và phần mềm.
- Hiển thị thay đổi release mới mà không bắt người dùng đọc release notes ngoài app.

## Phạm vi

### In scope

- Research phong cách Unsloth: typography, spacing, depth/glass, hình nền, màu và cách tổ chức information.
- Design system hiện có: theme tokens, dark/light, glass/acrylic nếu khả dụng trên Blazor Hybrid/WebView2.
- Trang About: tên/version, mô tả, license, links tài liệu, credits/open-source notice.
- User Manual/User Guide/Docs: nội dung hoặc link đến docs trong repo/site.
- What’s New: danh sách thay đổi release gần nhất, dismissal state và link chi tiết.

### Out of scope

- Đổi nghiệp vụ provider/proxy/statistics.
- Viết lại toàn bộ information architecture nếu có thể dùng About/Docs hiện có.
- Quảng cáo/third-party tracking.

## User Scenarios & Testing *(mandatory)*

### User Story 1 — Giao diện có bản sắc nhất quán (P1)

Người dùng nhận thấy giao diện mới nhất quán giữa các trang, không lẫn giữa nhiều style cũ/mới.

**Independent Test**: Review các trang chính ở dark/light và so với design tokens đã chốt.

**Acceptance Scenarios**:

1. **Given** theme hiện chọn, **When** chuyển giữa các trang, **Then** màu/spacing/depth nhất quán.
2. **Given** hiệu ứng kính/hình nền, **When** chạy trên WebView2 hiện tại, **Then** không làm unreadable hoặc tụt hiệu năng đáng kể.
3. **Given** người dùng tắt animation/hình nền nếu có setting, **When** reload, **Then** preference được giữ.

### User Story 2 — Tìm tài liệu dễ (P1)

Người dùng mở About và vào được Manual/Guide/Docs mà không cần tìm file thủ công.

**Independent Test**: Từ UI mở từng tài liệu; kiểm tra nội dung/link và version.

**Acceptance Scenarios**:

1. **Given** mở About, **When** chọn User Manual, **Then** sổ tay hướng dẫn sử dụng hiển thị/mở đúng.
2. **Given** mở About, **When** chọn Documentation, **Then** tài liệu cài đặt/cấu hình/tính năng truy cập được.
3. **Given** offline, **When** mở local docs, **Then** không phụ thuộc bắt buộc vào internet nếu docs được bundle.

### User Story 3 — Biết release mới có gì (P2)

Sau khi cập nhật, người dùng thấy What’s New tóm tắt thay đổi và có thể đóng/xem chi tiết.

**Independent Test**: Chạy release có release notes; mở app lần đầu sau update.

**Acceptance Scenarios**:

1. **Given** release mới hơn lần xem gần nhất, **When** mở app, **Then** What’s New hiện tóm tắt.
2. **Given** người dùng đã đóng, **When** mở lại cùng release, **Then** không hiện lại nuisance.
3. **Given** release mới hơn, **When** mở lại, **Then** What’s New cập nhật theo version hiện tại.

### Edge Cases

- Windows high contrast, text scaling và reduced motion.
- Hình nền làm tương phản chữ không đạt.
- Docs offline/version lệch với app.
- What’s New chứa link ngoài khi app offline.
- License của tài liệu/reference không cho phép sao chép.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Giao diện mới phải có design direction rõ, nhất quán và có thể cấu hình theme hiện có.
- **FR-002**: Hiệu ứng kính/hình nền phải giữ accessibility và không chặn thao tác.
- **FR-003**: Trang About phải hiển thị thông tin phần mềm và dẫn tới User Manual, User Guide, Documentation.
- **FR-004**: Tài liệu phải nói được cài đặt, sử dụng, cấu hình và tính năng chính.
- **FR-005**: What’s New phải gắn với version và chỉ hỏi lại khi có release mới hơn hoặc người dùng mở chủ động.
- **FR-006**: Không vi phạm license khi tham khảo Unsloth; ghi nguồn nếu lấy asset/code được phép.
- **FR-007**: Không thay đổi hành vi nghiệp vụ đã kiểm chứng.

### Key Entities

- **Visual Tokens**: màu, typography, spacing, radius, depth, background.
- **About Content**: app info, version, license, docs links.
- **Documentation Set**: Manual, Guide, Docs.
- **What’s New Entry**: version, highlights, link, last seen version.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: 100% trang chính dùng cùng token/direction đã duyệt.
- **SC-002**: Review accessibility không có lỗi tương phản nghiêm trọng ở dark/light.
- **SC-003**: 100% link About mở được tài liệu tương ứng.
- **SC-004**: What’s New chỉ hiện lại đúng khi có version mới hơn hoặc người dùng chủ động mở.

## Assumptions

- Unsloth được dùng làm reference phong cách, không phải dependency hoặc nguồn copy mặc định.
- Glass/background phải có fallback khi WebView2/Windows policy hạn chế.
- Nội dung docs tiếng Việt là ưu tiên, English có thể thêm sau nếu dễ.