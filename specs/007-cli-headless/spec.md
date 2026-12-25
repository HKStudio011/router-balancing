# Feature Specification: CLI và Headless Mode

**Feature Branch**: `007-cli-headless`  
**Created**: 2026-12-25  
**Status**: Draft backlog — chưa phê duyệt implementation; bắt buộc sau `006-ui-core-separation`

**Input**: Người dùng thiếu chức năng CLI/headless mode cho app và yêu cầu làm sau khi tách UI/Core.

## Mục tiêu

Cung cấp cách chạy và điều khiển router-balancing không cần giao diện MAUI/Blazor, reuse Core/Owner/Keeper hiện có và có exit code/log rõ cho automation.

## Phạm vi đề xuất

### In scope

- Headless host không tray, không cửa sổ, không Blazor UI.
- Lệnh tối thiểu: start, stop, status, và chạy foreground như service tạm.
- Cấu hình đọc từ DB/settings hiện có; không tạo hệ config riêng.
- Log/progress dùng kênh hiện có, không in secret.
- Exit code ổn định cho script.

### Out of scope

- Thay thế hoàn toàn tray/UI.
- Cài Windows Service bằng installer mới.
- Đổi proxy/provider/update contract.
- GUI điều khiển từ xa.

## User Scenarios & Testing *(mandatory)*

### User Story 1 — Chạy không giao diện (P1)

Người dùng hoặc script khởi động router trên máy không cần UI, ví dụ máy server hoặc automation.

**Independent Test**: Chạy CLI headless trên Windows, kiểm tra process, public listener và request qua fake provider.

**Acceptance Scenarios**:

1. **Given** cấu hình hợp lệ, **When** chạy headless start, **Then** Owner/Keeper/public listener sẵn sàng và request thành công.
2. **Given** headless đang chạy, **When** kiểm tra status, **Then** trả trạng thái và port nhất quán với UI.
3. **Given** headless đang chạy, **When** chạy stop, **Then** process dừng đúng và không để orphan.

### User Story 2 — Automation nhìn thấy lỗi rõ (P1)

Script có thể phân biệt thành công, đang chạy, cấu hình lỗi và lỗi runtime.

**Independent Test**: Chạy các kịch bản hợp lệ/lỗi và kiểm tra exit code + log.

**Acceptance Scenarios**:

1. **Given** cấu hình lỗi, **When** start, **Then** exit code khác 0 và log nêu nguyên nhân đã redact.
2. **Given** đã chạy, **When** start lần hai, **Then** hành vi idempotent hoặc báo rõ theo decision.
3. **Given** đang stop, **When** interrupt, **Then** không làm hỏng queue/dataset hơn shutdown hiện có.

### User Story 3 — Tách UI/Core được reuse (P2)

CLI không kéo theo Blazor/MAUI UI.

**Independent Test**: Kiểm tra project references và publish output của CLI.

**Acceptance Scenarios**:

1. **Given** CLI project, **When** build, **Then** không reference UI project.
2. **Given** publish CLI, **When** chạy trên máy có runtime cần thiết, **Then** không cần mở cửa sổ UI.

### Edge Cases

- Single instance giữa UI và CLI.
- Owner/Keeper đã chạy từ UI.
- Port bị chiếm.
- DB migration đang chạy.
- Update đang drain.
- CLI chạy từ thư mục khác install root.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Hệ thống phải cung cấp headless mode không tạo cửa sổ UI/tray.
- **FR-002**: CLI phải reuse Core/Owner/Keeper và cấu hình hiện có, không tạo storage/pipeline song song.
- **FR-003**: Start/stop/status phải có exit code và thông báo lỗi đủ để automation xử lý.
- **FR-004**: Headless và UI không được làm corruption single-instance/Owner state.
- **FR-005**: Log không chứa secret/prompt/response body.
- **FR-006**: Release này phải dựa trên kiến trúc sau khi UI/Core đã tách.

### Key Entities

- **Headless Host**: process không UI điều phối Owner/Keeper.
- **CLI Command**: action, exit code, output.
- **Runtime State**: dùng chung với UI hiện có.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: Headless start/status/stop đạt 100% acceptance test không mở UI cửa sổ.
- **SC-002**: Request qua fake provider thành công ở headless mode.
- **SC-003**: 0 orphan process sau stop/interrupt trong test.
- **SC-004**: CLI không reference UI project.

## Assumptions

- CLI là Windows-first đồng hành với app hiện tại.
- Chưa yêu cầu installer/Windows Service trong release đầu.
- Tên lệnh và tập command cuối sẽ chốt khi clarify; plan không hardcode trước khi spike.