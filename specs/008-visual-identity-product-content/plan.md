# Implementation Plan: Visual Identity và Product Content

**Branch**: `008-visual-identity-product-content` | **Date**: 2026-12-25 | **Spec**: [spec.md](spec.md)

**Dependency**: nên làm sau `006-ui-core-separation`; có thể sau `007-cli-headless` để visual change tập trung ở UI project.

## Summary

Research Unsloth để rút ra direction, biến thành design tokens trong UI project, thêm About/Docs và What’s New. Không đổi nghiệp vụ.

## Technical Context

**Reference**: `https://github.com/unslothai/unsloth`; cần đọc README/docs/UI screenshot và license trước khi dùng asset/code.

**Current UI**: Blazor Hybrid Razor + Tailwind/Vite build trong `vite-project`, output `wwwroot/build`; theme service hiện có.

**Storage**: AppSettings cho preference; What’s New last-seen version có thể nằm trong AppSettings, không cần table mới trừ khi clarify chốt khác.

**Testing**: visual review, build frontend, component/render test nếu có, manual accessibility check.

**Constraints**: Không sao chép license không cho phép; giữ hiệu năng WebView2; tương thích dark/light.

## Approach

1. **Research spike**: ghi lại những gì học được từ Unsloth: layout, typography, màu, depth, hình nền, cách giới thiệu product; kiểm tra license.
2. **Design proposal**: đưa 2–3 direction text/prototype để người dùng chọn; nếu dùng visual companion chỉ khi người dùng chấp nhận.
3. **Tokenize**: cập nhật Tailwind/CSS theme variables và ThemeService hiện có; tránh hardcode rải rác.
4. **Glass/background**: dùng CSS backdrop/gradient/image có fallback; thêm reduced-motion/high-contrast check.
5. **About page**: thêm route/navigation hiện có; nội dung version từ assembly, license, docs links.
6. **Docs**: ưu tiên bundled Markdown/HTML để offline; nếu link site thì có fallback offline.
7. **What’s New**: đọc release notes/change log theo version; lưu last seen; hiện once per version và manual reopen.
8. **Verify**: chạy Vite build, commit `wwwroot/build` nếu đổi; manual review các trang.

## Files likely affected

```text
router-balancing/Components/Pages/About.razor       # mới, sau khi tách có thể ở UI project
router-balancing/Components/Layout/                 # navigation nếu cần
router-balancing/vite-project/src/css/              # tokens/style
router-balancing/Services/ThemeService.cs           # nếu preference mở rộng
router-balancing/wwwroot/build/                     # output đã build
docs/ hoặc specs/                                   # nguồn docs
router-balancing/Components/Shared/                 # What’s New modal/banner
```

## Phases

1. Research Unsloth + license report.
2. Chọn visual direction với người dùng.
3. Implement tokens/background/glass có fallback.
4. About + docs.
5. What’s New.
6. Visual/accessibility review và full build.

## Open questions before implementation

- Docs là file trong app, file trong repo, hay link website?
- What’s New hiện ở trang chủ, modal sau update, hay trung tâm thông báo?
- Hình nền mặc định là abstract gradient, ảnh có license rõ, hay do người dùng chọn?
- Có cần light/dark riêng cho glass hay dùng cùng token?

## Risks

- Glass/background có thể giảm tương phản và hiệu năng trên máy yếu.
- Copy reference sai license.
- Docs nhanh lỗi thời nếu không gắn version.
- What’s New trở thành nuisance nếu dismissal state sai.

## Deferred

- CLI/headless không phụ thuộc visual này.
- Provider/proxy changes không kéo vào release này.