# Router Balancing v1.13.5 — Release Candidate

Đây là **prerelease phục vụ manual acceptance**, chưa phải bản full/latest. Không bật auto-update từ `v1.12.4` trong bước này.

## Thay đổi chính

- Component-aware update cho App, Keeper, Owner và combined updates; chỉ thay component được khai báo trong signed manifest.
- Updater chạy từ package vừa tải sau verification, có independent supervisor cho self-update và forced-crash recovery.
- Previous release được tải on-demand khi recovery cần; package không nhét previous binaries.
- Progress dùng chung giữa các process, terminal cleanup có giới hạn và diagnostics redact API key/capability/private key/prompt-response.
- Giữ Dataset Export và shared request/rate-limit state qua handoff/restart.
- Root entry point duy nhất cho App/Owner/Keeper; package có `bundle.json` và `component-manifest.json`.
- Nâng `Microsoft.Extensions.Validation` lên **10.0.16** để vá CVE-2026-136568/GHSA-rqwp-67g9-2w53.

## Packaging

- Không chứa `LegacyMigration/package.zip`, `.sig`, `LegacyBackup/v1.12.4`, nested previous-generation package hoặc LegacyBackup.
- Local RC package đo được **293,063,330 bytes** trước production signing; GitHub asset cuối và hashes nằm trong `SHA256SUMS.txt` do workflow tạo.
- App `FileVersion=1.13.5.0`.

## Automated verification

- Full serial suite: **2196 total / 2154 passed / 0 failed / 42 skipped**.
- Windows self-contained Release publishes: **PASS, 0 warnings/errors**.
- Vulnerable dependency scan sau patch: **không còn package có advisory đã biết**.
- Local component package file sets và SHA-256 manifests đã kiểm lại toàn bộ.

## Giới hạn / cần manual test

Prerelease này chưa chứng minh full acceptance cho fresh interactive UI, Windows logon, standard-user component/self-update matrix và real released `v1.12.4` rollback request/settings/dataset. Ngưởi dùng sẽ kiểm các scenarios này thủ công trước quyết định promote full/latest.

Nếu gặp lỗi, giữ lại update journal/outcome và không xóa `RecoveryRequired` evidence. Không dùng production provider quota để test; ưu tiên fake provider và dữ liệu sao lưu.
