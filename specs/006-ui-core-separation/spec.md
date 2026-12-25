# Feature Specification: Tách UI và Core

**Feature Branch**: `006-ui-core-separation`  
**Created**: 2026-12-25  
**Status**: Draft backlog — chưa phê duyệt implementation

**Input**: Người dùng muốn tham khảo `D:\Code\template` để tách UI và Core khỏi MAUI app hiện tại, làm App thành host mỏng và chuẩn bị nền cho CLI/headless, redesign giao diện và bảo trì lâu dài.

## Mục tiêu

- Tách Razor Components/Blazor UI khỏi project MAUI host theo mẫu `CreatorFlow.App` + `CreatorFlow.UI` + `CreatorFlow.Core`.
- Giữ hành vi giao diện và nghiệp vụ hiện tại không đổi trong release tách cấu trúc.
- Xác định rõ ranh giới: UI không chứa logic proxy/provider/storage; Core không phụ thuộc Blazor/MAUI; App chỉ composition root, platform lifecycle và DI.

## Phạm vi

### In scope

- Tạo project UI Razor Class Library tương ứng.
- Chuyển `Components/`, CSS/JS assets phục vụ UI và service thuần UI sang project UI nếu phù hợp.
- Giữ `RouterBalancing.Core` làm thư viện nghiệp vụ chính.
- App chỉ còn `App.xaml`, `MauiProgram`, platform code, tray, window, startup và DI wiring.
- Bảo đảm build/publish/update package hiện có vẫn tạo ra cùng payload runtime.

### Out of scope

- Redesign visual/hình nền/glass UI.
- Thêm CLI/headless mode.
- Đổi routing, provider, proxy, database schema hoặc update contract.
- Hỗ trợ nền tảng mới.

## User Scenarios & Testing *(mandatory)*

### User Story 1 — Người dùng không nhận ra thay đổi cấu trúc (P1)

Sau khi tách, người dùng mở app và thực hiện các thao tác hiện có; giao diện, tên route, dữ liệu và hành vi không đổi.

**Independent Test**: Chạy app từ package/build mới và so sánh các trang chính: Dashboard, Providers, Combos, Tools, Settings, Logs.

**Acceptance Scenarios**:

1. **Given** build sau tách, **When** mở các trang chính, **Then** nội dung và điều hướng giống trước.
2. **Given** request hoàn tất, **When** xem Live Trace/Stats, **Then** dữ liệu như trước.
3. **Given** cập nhật từ release trước, **When** update xong, **Then** App/Owner/Keeper khởi động và request thành công.

### User Story 2 — Builder thấy ranh giới rõ (P1)

Nhà phát triển có thể biết code UI nằm ở đâu, code nghiệp vụ nằm ở đâu và project nào được phép phụ thuộc project nào.

**Independent Test**: Đọc solution/project references và chạy build/test; không có reference ngược từ Core lên UI/App.

**Acceptance Scenarios**:

1. **Given** solution mới, **When** xem project references, **Then** App reference UI/Core; UI reference Core; Core không reference UI/App.
2. **Given** một service nghiệp vụ, **When** tìm vị trí, **Then** nó nằm trong Core hoặc một project backend riêng, không nằm trong UI.
3. **Given** một component/page, **When** build, **Then** nó được biên dịch từ project UI.

### User Story 3 — Nền cho CLI/headless và redesign (P2)

Release sau có thể tạo host CLI hoặc theme mới mà không phải nhân bản UI/MAUI.

**Independent Test**: Thiết kế tài liệu kiến trúc xác định seams cho headless host và theme/API UI.

**Acceptance Scenarios**:

1. **Given** Core không phụ thuộc UI, **When** tạo headless host, **Then** có thể reuse service mà không kéo Blazor/MAUI.
2. **Given** UI nằm trong RCL, **When** thêm theme/background, **Then** thay đổi tập trung ở UI/assets.

### Edge Cases

- Platform-specific code (`Platforms/Windows`) không được chuyển nhầm sang RCL nếu phụ thuộc WinUI/WinForms.
- Static web assets/`wwwroot/build` phải tiếp tục được App publish đúng đường dẫn.
- DI registration có thể phụ thuộc scoped Blazor service; cần giữ lifetime.
- Update manifest/package path không được đổi ngoài ý muốn.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Hệ thống phải có project UI riêng chứa Razor Components/pages/layout/shared UI và asset UI liên quan.
- **FR-002**: App project phải giảm thành host/composition root, không chứa nghiệp vụ proxy/provider/storage.
- **FR-003**: Core không được reference UI hoặc App.
- **FR-004**: Hành vi UI và API hiện có không được thay đổi trong release tách cấu trúc.
- **FR-005**: Build, test, publish và component update package phải xanh sau tách.
- **FR-006**: Tài liệu kiến trúc phải nêu ranh giới dependency và cách thêm host mới như CLI/headless.

### Key Entities

- **UI Project**: Razor Class Library cho Blazor Hybrid.
- **App Host**: MAUI/WinUI platform lifecycle, tray, window, startup, DI.
- **Core**: nghiệp vụ, storage, engine, provider, proxy, update.
- **Composition Root**: nơi đăng ký service và nối UI với Core.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: 0 reference từ Core lên UI/App.
- **SC-002**: 100% trang chính và luồng request hiện có hoạt động sau tách.
- **SC-003**: Package update smoke test đạt với cùng component layout.
- **SC-004**: Full test suite và Windows Release build xanh.

## Assumptions

- `D:\Code\template` là tham chiếu cấu trúc, không sao chép tên hay thương hiệu CreatorFlow.
- Release này là structural refactor; visual redesign thuộc `008`.
- Không đổi install path hoặc update contract.