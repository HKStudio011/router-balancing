# Feature Specification: Nâng .NET 11

**Feature Branch**: `013-net11-upgrade`  
**Created**: 2026-12-25  
**Status**: Draft backlog — chưa phê duyệt implementation

**Input**: Người dùng muốn nâng app lên .NET 11.

## Mục tiêu

- Nâng target framework/toolchain lên .NET 11 khi MAUI/workload/dependency tương thích.
- Giữ hành vi app, package và update contract không đổi.
- Cô lập upgrade khỏi thay đổi tính năng để dễ bisect regression.

## Phạm vi

### In scope

- Audit .NET 11 SDK/workload/MAUI/WindowsAppSDK/dependency compatibility.
- Nâng TFM và package khi cần.
- Fix breaking change build/runtime.
- Chạy full test, package smoke và update acceptance.

### Out of scope

- Thêm tính năng mới trong cùng release.
- Redesign UI.
- Đổi runtime strategy nếu không bắt buộc bởi upgrade.

## User Scenarios & Testing *(mandatory)*

### User Story 1 — App chạy như cũ trên .NET 11 (P1)

Người dùng không nhận thấy thay đổi chức năng sau upgrade.

**Independent Test**: Build/publish .NET 11, chạy package smoke và full suite.

**Acceptance Scenarios**:

1. **Given** source đã nâng, **When** build Windows Release, **Then** 0 error và warning được review.
2. **Given** package mới, **When** chạy App/Owner/Keeper, **Then** request fake provider thành công.
3. **Given** update từ release trước, **When** update xong, **Then** acceptance hiện có đạt.

### User Story 2 — Dependency tương thích (P1)

Dependency/ MAUI workload không kéo runtime cũ hoặc file thừa.

**Independent Test**: Dependency graph và package hygiene guard.

**Acceptance Scenarios**:

1. **Given** nâng TFM, **When** list packages, **Then** không có package conflicting hoặc downgrade im lặng.
2. **Given** publish, **When** chạy hygiene guard, **Then** không xuất hiện artifact mới không giải thích được.
3. **Given** self-contained, **When** đo size, **Then** không tăng bất thường ngoài lý do đã ghi.

### Edge Cases

- .NET 11 preview/STS policy và servicing channel.
- MAUI workload chưa hỗ trợ.
- WindowsAppSDK/WebView2 breaking change.
- Single-file/native AOT assumptions.
- Update từ runtime .NET 10 sang .NET 11.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Release chỉ nâng sau khi chứng minh .NET 11 SDK/workload và dependency chính tương thích.
- **FR-002**: Hành vi app, update contract và data format không đổi.
- **FR-003**: Full test suite, Windows Release build và package smoke phải xanh.
- **FR-004**: Package size/bundle manifest phải được đo và so sánh với release trước.
- **FR-005**: Nếu có breaking change, phải ghi migration/decision riêng.

### Key Entities

- **Target Framework**: TFM và runtime channel.
- **Workload**: MAUI/Windows compatibility.
- **Upgrade Evidence**: build/test/package/size.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: 100% build target Windows dùng .NET 11 nếu quyết định nâng; các TFM khác giữ tương thích hoặc có decision rõ.
- **SC-002**: Full suite failed 0.
- **SC-003**: Package smoke và update acceptance đạt.
- **SC-004**: Không có dependency conflict hoặc artifact lạ không giải thích.

## Assumptions

- .NET 11 phải là channel hỗ trợ/servicing phù hợp tại thời điểm làm, không dùng preview cho production nếu chưa chốt.
- Upgrade để sau cùng để tránh nhân bản conflict với feature release.
- Nếu MAUI chưa hỗ trợ, release này defer thay vì ép TFM.