# Router Balancing v1.13.6 — Release

Bản vá hotfix từ `v1.12.4`, được promote thành latest sau isolated và production clean update PASS. Các manual gates còn mở được ghi rõ trong `verification.md`.

## Đã sửa

- Quarantine previous payload/WebView2 giờ nằm cùng volume với install root, sửa lỗi `Source and destination path must have identical roots` khi AppData và thư mục cài đặt ở hai ổ khác nhau.
- Crash recovery của flat quarantine ghi lại source root để restore đúng nested generation hoặc install root.
- Tương thích với quarantine WebView2 cũ do `v1.13.5` đặt trong AppData.
- Modal cập nhật toàn màn hình chỉ chặn input khi update đang chạy. Terminal/recent progress hiển thị dạng card không chặn và đóng được.
- Root `router-balancing.exe` vẫn là console bootstrapper: nó hiện ngắn trong lúc migration/readiness rồi tự đóng sau khi App được khởi động; đây không phải App crash.

## Kiểm chứng

- Full serial suite cuối: **2225 total / 2183 passed / 0 failed / 42 skipped**.
- Simulated update từ released `v1.12.4` với package chứa fix: **PASS**.
- Cross-volume recovery và legacy AppData quarantine có regression riêng; kết quả final sẽ ghi trong `verification.md`.
- Isolated E2E từ `v1.12.4` lên `v1.13.6` trên `DESKTOP-81BG` trong interactive session 4: **PASS**; migration `Committed`, App/Owner/Keeper khởi động và responsive. Launch từ service session 0 không phải GUI acceptance và đã được phân biệt rõ trong evidence.
- Clean production update `v1.12.4 → v1.13.6` trên `DESKTOP-81BG`: **PASS**; failed `v1.13.5` install/state được backup trước khi update, sau update App/Owner/Keeper responsive và state là `Committed`. Đây là elevated interactive test, không phải standard-user matrix.

## GitHub release asset

- `router-balancing-v1.13.6-win.zip`: **311,952,856 bytes**, SHA-256 `deadc7055909fe0125d5cfa8b0661ebd4ac96009efd06407b1d7a5cde6fc89b4`.
- `router-balancing-v1.13.6-win.zip.sig`: SHA-256 `ef576d8e968fbbf285844ac69e92d27c4d95d6ecbc94b048661a8d5508a57d16`.
- ECDSA release signature, `SHA256SUMS.txt`, GitHub asset digest và build provenance cho ZIP/`.sig` đã verify **PASS**.
- Payload có 1,592 bundle files / 1,588 component files, **3,180 manifest entries** khớp SHA-256; App `FileVersion=1.13.6.0`; không chứa `LegacyMigration/`, `LegacyBackup/` hoặc WebView runtime entries.

## Giới hạn

Fresh interactive UI, Windows logon, standard-user full matrix và real rollback acceptance vẫn là manual gates. Không đánh dấu các mục này là PASS.