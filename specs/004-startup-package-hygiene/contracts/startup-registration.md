# Contract: Startup Registration

## Registry hiện tại

- Key: `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`
- Value: `router-balancing`
- Giá trị: đường dẫn bọc trong nháy kép.

## Hành vi chuẩn

1. `StartWithWindows=true` và target hiện tại hợp lệ → value trỏ root entry point hiện hành.
2. Target cũ không còn tồn tại hoặc trỏ sai đường dẫn sau update → ghi lại target hiện hành.
3. `StartWithWindows=false` → xóa value.
4. Lỗi registry không được chặn app khởi động; phải log lỗi.
5. Entry phải suy ra icon từ root executable; không ghi thêm secret hoặc đường dẫn phụ thuộc máy cũ.

## Tương thích layout

- Stable layout: ưu tiên root `router-balancing.exe`.
- Layout cũ có `router-balancing-launcher.cmd`: chỉ dùng khi root exe không phải entry point hợp lệ; nếu vẫn dùng, đường dẫn này không được tạo terminal window trong lần audit release này.
- Không tự đổi cơ chế registry từ Run key sang Startup Folder trong release này.

## Kiểm chứng bắt buộc

- Unit test hiện có cho stable/generation layout tiếp tục xanh.
- Windows logon acceptance hiện có tiếp tục chứng minh app start và fake request thành công.
- Nếu thay đổi target resolution, phải có test path cũ/path mới và regression update.