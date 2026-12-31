# Release Roadmap

Tài liệu này là chỉ mục điều phối; nguồn sự thật chi tiết của từng release là thư mục Spec Kit tương ứng. Không coi mục draft là đã được duyệt implementation.

| Release | Feature | Chủ đề | Trạng thái |
|---|---|---|---|
| 1.13.7 | `004-startup-package-hygiene` | Root entry point headless, icon, loại `vite-project`, audit 3 DLL OnnxRuntime, package guard/size | **PUBLISHED + verified** (re-release sau khi gỡ; người dùng v1.13.6 cần update thủ công — button-update broken trong v1.13.6) |
| 1.14.0 | `005-request-observability-stats` | Request info/lịch sử model, waiting vs executing, combo→model, cancel reason, API Monitor states, stats model/account | Implementation T001–T012 hoàn tất trên nhánh `005-request-observability-stats` (spec Approved, verification đủ) — chờ merge + release |
| 1.15.0 | `006-ui-core-separation` | Tách UI Razor Class Library theo `D:\Code\template`, App thành host mỏng | Draft backlog |
| 1.16.0 | `007-cli-headless` | CLI/headless mode cho app sau khi tách UI/Core | Draft backlog |
| 1.17.0 | `008-visual-identity-product-content` | Phong cách hiển thị/hình nền kính lấy cảm hứng Unsloth, About, User Manual/Guide/Docs, What’s New | Draft backlog |
| 1.18.0 | `009-provider-compatibility` | Research opencode2api/v2 và fork; 9router cho Antigravity/Codex; ẩn OpenCode nếu không dùng được | Draft backlog |
| 1.19.0 | `010-proxy-quota-resilience` | Proxy HTTPS/SOCKS5/TLS, retry account khi rate limit, công cụ theo dõi quota | Draft backlog |
| 1.20.0 | `011-secure-backup-restore` | Import/export database, mật khẩu mã hóa JSON, Windows Hello/PIN (issue #78) | Draft backlog |
| 1.21.0 | `012-lan-https` | HTTPS cho LAN, certificate/trust/firewall | Draft backlog |
| 1.22.0 | `013-net11-upgrade` | Nâng .NET 11 cô lập với thay đổi tính năng | Draft backlog |

## Thứ tự phụ thuộc chính

1. `004` phải xong trước khi release 1.13.7 vì liên quan trực tiếp đến package/launch hiện tại.
2. `005` nên xong trước `006` để UI separation không phải di chuyển các màn hình đang thay đổi dữ liệu cùng lúc.
3. `007` bắt buộc sau `006` theo yêu cầu người dùng.
4. `008` nên sau `006`/`007` để redesign không phải làm hai lần trên cấu trúc cũ.
5. `009` và `010` có thể đổi thứ tự nếu research provider cho kết quả chặn; không được mix vào cùng release.
6. `011` và `012` là security-sensitive, cần spec/plan riêng và review bảo mật.
7. `013` để cuối trừ khi có ràng buộc bảo mật/dependency buộc nâng sớm.

## Quy tắc cập nhật

- Khi bắt đầu một release, chuyển spec từ Draft sang Approved sau khi người dùng duyệt chi tiết.
- Chỉ tạo `tasks.md` sau khi `spec.md` và `plan.md` của release đó được duyệt.
- Mọi release giữ nguyên nguyên tắc: không tự promote release, không tạo worktree trừ khi được yêu cầu, TDD cho behavioral change.