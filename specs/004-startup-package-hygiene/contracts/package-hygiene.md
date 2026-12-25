# Contract: Package Hygiene Guard

## Vị trí kiểm tra

Guard phải chạy trên package/staging cuối cùng trước khi ghi `component-manifest.json`/`bundle.json` và trước khi ZIP release. Legacy bridge path, nếu còn được workflow sử dụng, phải dùng cùng rule set.

## Forbidden rules khởi điểm

- `vite-project/**`
- `node_modules/**`
- `Generations/**`
- `LegacyMigration/**`
- `LegacyBackup/**`
- ZIP nested bên trong payload
- File hoặc thư mục khớp `*onnxruntime*`; người dùng xác nhận build có 3 DLL. Guard chỉ được nới cho đúng các DLL đó sau khi trace nguồn và chứng minh cần, kèm exemption được duyệt

Forbidden có ưu tiên cao hơn Required.

## Required rules khởi điểm

- `router-balancing.exe`
- `router-balancing.runtimeconfig.json`
- `hostfxr.dll`
- `bundle.json`
- `component-manifest.json`
- `App/router-balancing.exe`
- `App/RouterBalancing.Updater.exe`
- `Keeper/RouterBalancing.Keeper.exe`
- `Owner/RouterBalancing.SocketOwner.exe`
- `runtimes/win-x64/native/opencode-proxy.exe`
- WebView runtime/native asset hiện có trong payload hợp lệ

Danh sách required không được hard-code trùng ở nhiều nơi; cần một nguồn rule duy nhất cho script và test.

## Hành vi khi vi phạm

- Package command trả exit code khác 0.
- Error message nêu đường dẫn vi phạm và reason.
- Không ghi manifest cuối khớp với package vi phạm.
- Không phát hành ZIP chứa vi phạm.

## Size evidence

Guard hoặc bước đóng gói phải xuất được:

- bytes package cuối
- số file
- số manifest entry
- dung lượng theo component
- so sánh với baseline `1.13.6`

Mục tiêu spec là giảm tối thiểu 15% so với ZIP baseline. Nếu không đạt, workflow có thể tiếp tục chỉ khi có decision artifact được duyệt; không tự hạ gate im lặng.

## Test bắt buộc

- Package sạch đi qua.
- Có `vite-project/package.json` thì fail.
- Có `onnxruntime.dll` thì fail trừ khi có exemption có bằng chứng.
- Thiếu required entry thì fail.
- Manifest hash sau guard khớp disk.
- Legacy bridge path, nếu còn chạy, cũng fail với cùng vi phạm.