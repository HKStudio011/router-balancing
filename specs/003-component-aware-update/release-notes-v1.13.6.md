# Router Balancing v1.13.6 — Prerelease hotfix

Bản vá prerelease cho manual acceptance từ `v1.12.4`. Không promote latest.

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

## Giới hạn

Fresh interactive UI, Windows logon, standard-user full matrix và real rollback acceptance vẫn là manual gates. Không đánh dấu các mục này là PASS.