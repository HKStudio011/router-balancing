# Implementation Plan: Tách UI và Core

**Branch**: `006-ui-core-separation` | **Date**: 2026-12-25 | **Spec**: [spec.md](spec.md)

## Summary

Tạo `RouterBalancing.UI` dạng Razor Class Library theo mẫu template, chuyển ownership UI từ MAUI app sang project này và giữ App làm host mỏng. Không thay đổi hành vi người dùng trong release này.

## Technical Context

**Language/Version**: C# / .NET 10; Razor Class Library; .NET MAUI Blazor Hybrid.

**Reference**: `D:\Code\template` có `CreatorFlow.App` reference `CreatorFlow.UI`; `CreatorFlow.UI` reference `CreatorFlow.Core`.

**Current structure**: UI (`Components/`, một phần `Services/`, `wwwroot`) nằm trực tiếp trong `router-balancing/`; Core/SocketOwner/Keeper/Updater đã tách ở `src/`.

**Testing**: build từng project, full xUnit suite, package smoke, UI manual comparison.

**Constraints**: Không đổi visual, route, DI lifetime hay package layout ngoài necessity; platform Windows code phải ở lại App nếu phụ thuộc WinUI/WinForms.

## Target structure

```text
router-balancing/                 # App host mỏng
src/RouterBalancing.UI/           # Razor Class Library UI
src/RouterBalancing.Core/         # nghiệp vụ hiện có
src/RouterBalancing.SocketOwner/
src/RouterBalancing.Keeper/
```

Tên project cuối có thể điều chỉnh theo convention solution, nhưng không dùng tên thương hiệu template.

## Approach

1. **Inventory**: liệt kê file trong `router-balancing/Components`, `Services`, `wwwroot`, `Platforms`, phân loại UI / host / platform / backend.
2. **Scaffold UI RCL**: tạo project UI với `Microsoft.AspNetCore.Components.Web`, reference Core; thêm `_Imports.razor`, `Routes.razor` hoặc tương đương theo cơ chế hiện có.
3. **Move ownership**: chuyển Components/pages/layout/shared và service thuần UI sang UI project; giữ DI extension trong UI hoặc App tùy phụ thuộc.
4. **Thin App**: App chỉ còn MauiProgram, App.xaml, platform lifecycle, tray, window, startup registration và composition root.
5. **Assets**: bảo đảm `wwwroot/build`, CSS/JS và scoped CSS được reference đúng từ RCL/App; nếu cần, giữ asset ở App và chỉ chuyển code.
6. **Build guards**: thêm topology test kiểm tra dependency direction và không có file UI còn trong App ngoài host code.
7. **Verification**: chạy UI manual so sánh, full test, publish package smoke.

## Files likely affected

```text
router-balancing.slnx
router-balancing/router-balancing.csproj
router-balancing/App.xaml.cs
router-balancing/MauiProgram.cs
router-balancing/Components/**       # chuyển sang UI project
router-balancing/Services/**         # phân loại rồi chuyển giữ lại
router-balancing/wwwroot/**          # giữ reference/publish đúng
src/RouterBalancing.UI/              # project mới
router balancing test/Contracts/     # topology guard
```

## Phases

1. RED topology test cho project UI và dependency direction.
2. Scaffold UI project và move incremental theo nhóm file, build xanh từng bước.
3. Dọn App host và DI.
4. Asset/static web asset verification.
5. Full test/package/manual UI comparison.
6. Review and convergence.

## Open questions before implementation

- Service nào trong `router-balancing/Services` là UI-only và service nào nên chuyển về Core?
- `wwwroot/build` nên nằm trong UI RCL hay App host để tránh đổi static web asset pipeline?
- Có tách `RouterBalancing.UI.Tests` riêng hay giữ trong test project hiện tại?

## Risks

- RCL có thể làm thay đổi static web asset path và gây lỗi CSS/JS.
- Moving service có thể làm đổi DI lifetime hoặc platform availability.
- Update/package script giả định AppSource chứa toàn bộ UI; cần kiểm tra payload sau tách.
- Refactor lớn dễ che behavioral change; cần baseline screenshot/manual checklist.

## Dependencies

- Nên làm sau `005` để không di chuyển các UI đang thay đổi observability cùng lúc.
- Là điều kiện trước `007` CLI/headless và `008` visual identity.