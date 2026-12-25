# Contract: Root Entry Point

## Phạm vi

Root entry point là `router-balancing.exe` ở thư mục gốc package, đường dẫn người dùng gọi là “fast start”.

## Hành vi chuẩn

1. Nhận các tham số hiện có, gồm chế độ `--restore` dùng bởi recovery watcher.
2. Không cấp cửa sổ console/terminal trong đường khởi động thông thường.
3. Điều phối App/Owner/Keeper theo luồng stable launch hoặc migration hiện có.
4. Giữ exit code và outcome hiện tại: `0` thành công, mã lỗi hiện có khi thất bại.
5. Ghi diagnostic đã redact vào file hiện có; không phụ thuộc terminal để giữ bằng chứng.
6. Nếu thất bại trước khi App sẵn sàng, phải có ít nhất một kênh nhìn được hoặc file chẩn đoán trỏ được từ thông báo/lỗi khởi động.

## Icon

- Executable phải mang application icon Router Balancing hiện có.
- Icon phải đi cùng file khi copy/cập nhật; không phụ thuộc file icon riêng bên ngoài exe.
- Không yêu cầu xoá Windows icon cache.

## Tương thích

- Không đổi CLI contract của `--restore`.
- Không đổi install root resolution.
- Không đổi Owner/Keeper launch arguments.
- Không đổi startup registry value name.
- Nếu layout cũ còn launcher `.cmd`, đường dẫn đó phải được audit để không đưa terminal trở lại; release stable ưu tiên root exe.

## Kiểm chứng bắt buộc

- PE subsystem của root exe không được là CUI sau build Release.
- Chạy root exe từ Explorer/shortcut không để lại cửa sổ terminal khi thành công.
- Chạy trường hợp lỗi khởi động và xác nhận có log/thông báo.
- Regression `--restore` và stable launch hiện có phải xanh.