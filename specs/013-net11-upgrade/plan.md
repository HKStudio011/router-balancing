# Implementation Plan: Nâng .NET 11

**Branch**: `013-net11-upgrade` | **Date**: 2026-12-25 | **Spec**: [spec.md](spec.md)

## Summary

Nâng .NET 11 như một release cô lập: audit trước, đổi TFM/workload/package theo bằng chứng, sau đó chạy lại toàn bộ acceptance. Không mix với tính năng.

## Technical Context

**Current**: .NET 10 / `net10.0-*`, MAUI workload, WindowsAppSDK, xUnit, PowerShell packaging.

**Unknowns**: trạng thái support .NET 11 tại thời điểm implementation, MAUI workload compatibility, dependency upper bound.

**Testing**: full xUnit, Windows Release build, component package, update acceptance.

**Constraints**: Không đổi hành vi/data format; không tự dùng preview cho production nếu chưa có quyết định; không tăng package bất thường.

## Approach

1. **Compatibility spike**: kiểm tra SDK support, MAUI workload, WindowsAppSDK, EF/Grpc/SQLite/WebView2.
2. **Branch isolate**: chỉ chứa thay đổi upgrade.
3. **Nâng có kiểm soát**: SDK/TFM/package theo thứ tự, build từng project.
4. **Fix breaking changes**: khác biệt tối thiểu; không refactor kèm.
5. **Re-run hygiene**: package guard/size vì runtime có thể đổi.
6. **Acceptance**: full suite, package smoke, update từ release .NET 10.
7. **Document**: ghi channel/servicing và lý do chọn.

## Files likely affected

```text
Directory.Packages.props / *.csproj       # nếu có central package management
router-balancing.slnx
.github/workflows/release.yml
router balancing test/
specs/013-net11-upgrade/research.md
```

## Phases

1. Research compatibility.
2. RED build/test baseline.
3. Upgrade SDK/TFM/packages.
4. Fix compile/runtime breaks.
5. Full verification và package size comparison.
6. Review/convergence.

## Open questions before implementation

- .NET 11 channel nào được chấp nhận: STS/LTS theo lịch tại thời điểm làm?
- Có nâng tất cả TFM Android/iOS/MacCatalyst hay chỉ Windows?
- Có thay workload/SDK pinned trong CI không?
- Nếu MAUI chưa hỗ trợ, có giữ multi-target .NET 10 Windows và .NET 11 phần khác không?

## Risks

- MAUI/WinUI breaking change khó bisect nếu mix với feature.
- Dependency chưa repack có thể downgrade/im lặng conflict.
- Package size tăng do runtime mới.
- Update từ .NET 10 có thể cần runtime side-by-side.

## Dependencies

- Để cuối lộ trình hiện tại.
- Chỉ đảo thứ tự nếu có security deadline bắt buộc.