# Research: Startup và Vệ Sinh Package

**Feature**: 004-startup-package-hygiene  
**Date**: 2026-12-25  
**Spec**: [spec.md](spec.md)

## Bối cảnh đã kiểm chứng

- Release hiện tại trong `router-balancing.csproj` là `1.13.6`.
- Release notes `v1.13.6` ghi root `router-balancing.exe` là console bootstrapper, còn package baseline là 311.952.856 byte.
- Root bootstrapper đến từ `src/RouterBalancing.LegacyMigrationBootstrap`, có `<OutputType>Exe</OutputType>` và `<AssemblyName>router-balancing</AssemblyName>`; đây là nguồn console window khi mở từ root.
- `StartupRegistration` ưu tiên `router-balancing-launcher.cmd` nếu tồn tại, ngược lại dùng root exe. Launcher generation hiện gọi `pwsh`, nên cần rà riêng để không đưa terminal trở lại qua đường khởi động cùng Windows.
- Package stable hiện được `scripts/publish-component-package.ps1` dựng bằng cách copy toàn bộ App/Keeper/Owner payload; guard hiện chỉ cấm `Generations`, `LegacyMigration`, `LegacyBackup` và ZIP nested, chưa có danh sách file bị cấm hoặc size budget.
- App project nằm trong `router-balancing/`, còn mã nguồn frontend nằm tại `router-balancing/vite-project/`. SDK default item và Static Web Assets đưa một số file JSON của `vite-project` vào publish output.

## Số đo publish local (2026-12-25)

Lệnh publish thực tế trên Windows x64 Release, self-contained:

| Thành phần | File | Bytes | xấp xỉ |
|---|---:|---:|---:|
| App | 856 | 344.432.497 | 328 MB |
| Keeper | 357 | 121.495.757 | 116 MB |
| Owner | 357 | 121.660.208 | 116 MB |
| Root bootstrap | 3 | 114.203.912 | 109 MB |

Ghi chú: đây là dung lượng giải nén từng component, không phải dung lượng ZIP release. ZIP 1.13.6 là 311.952.856 byte. Số liệu này chỉ dùng làm baseline audit; kết quả chính thức phải đo lại từ package cuối cùng sau khi sign/manifest/ZIP.

## Decision 1 — Xử lý terminal bằng cách đổi root bootstrapper sang Windows subsystem

**Decision**: Root bootstrapper sẽ được build dưới Windows GUI subsystem (`WinExe` hoặc tương đương) thay vì console subsystem, nhưng vẫn giữ exit code, tham số `--restore`, log file và recovery flow hiện có.

**Rationale**:

- Người dùng mở root exe trực tiếp; console subsystem khiến Windows cấp cửa sổ terminal ngay cả khi ứng dụng chỉ điều phối App/Owner/Keeper.
- Bootstrapper đã ghi diagnostic ra file (`legacy-stable-trace.log`, `legacy-app-launch.log`, `legacy-bootstrap-prefailure.log`, `update-progress.jsonl`, `legacy-updater.log`), nên thông tin không phụ thuộc terminal.
- Giữ một root exe đơn giản hơn tạo launcher VBS/hidden wrapper mới.

**Alternatives considered**:

1. **Giữ console và ẩn cửa sổ khi launch**: dễ lệch giữa Explorer, Registry và shortcut; không xử lý được trường hợp người dùng mở trực tiếp.
2. **Thay root exe bằng VBS/batch hidden launcher**: thêm file, thêm surface cần ký/manifest và dễ tái hiện vấn đề icon.
3. **Chuyển toàn bộ orchestration sang App**: phá component boundary hiện tại và release 1.13.6 đã chứng minh root bootstrapper cần làm việc này.

**Điều kiện bắt buộc**: lỗi trước khi App sẵn sàng phải có kênh nhìn được hoặc file chẩn đoán; không được ẩn cửa sổ bằng cách nuốt lỗi.

## Decision 2 — Icon gắn trực tiếp vào root entry point

**Decision**: Dùng lại `appicon.ico` hiện có làm application icon của root bootstrapper; không tạo bộ icon mới trong release này.

**Rationale**:

- “Fast start” đã được người dùng xác nhận là root entry point.
- Root exe hiện không có application icon riêng; icon MAUI của App không tự hiển thị cho root exe.
- Registry Run key không lưu icon riêng; nhận diện đến từ file thực thi/shortcut mà nó trỏ tới.

**Alternatives considered**:

1. **Tạo `.lnk` mới**: thêm artifact, phải đồng bộ path khi update và dễ lệch với registry hiện tại.
2. **Đặt icon cho launcher `.cmd`**: script không phải là nhận diện chính của root entry point và có thể mang lại console window.
3. **Thiết kế icon mới**: mở rộng phạm vi release và cần quyết định thương hiệu riêng.

**Giới hạn**: Windows có thể giữ icon cache cũ; release chỉ yêu cầu entry mới hiển thị đúng, không sửa cache hệ thống.

## Decision 3 — `vite-project` phải bị loại khỏi publish output bằng cấu trúc project, không xoá tay sau build

**Decision**: Đưa `vite-project` khỏi phạm vi static web asset/default content của App project và thêm guard package chặn thư mục này xuất hiện lại.

**Rationale**:

- Publish local hiện chứa `vite-project/package.json`, `package-lock.json`, `tsconfig.json`.
- Các file này không cần để chạy App đã build; `wwwroot/build` mới là output runtime.
- Xoá tay sau build sẽ không ngăn regression và không giải thích được nguyên nhân.

**Alternatives considered**:

1. **Move `vite-project` ra ngoài thư mục App**: sạch nhất nhưng ảnh hưởng lệnh build/tài liệu hiện có; có thể làm ở release sau nếu exclusion vẫn fragile.
2. **Xoá file trong script package trước khi ZIP**: triệu chứng được che, build output vẫn nhiễu.
3. **Giữ nguyên và chấp nhận**: phản trực tiếp yêu cầu vệ sinh package.

**Điều kiện bắt buộc**: frontend build hiện tại phải vẫn chạy và `wwwroot/build` không đổi ngoài ý muốn.

## Decision 4 — OnnxRuntime phải được truy vết từ artifact thật, không giả định có trong source hiện tại

**Decision**: Release này phải audit package/artifact nơi người dùng thấy `onnxruntime`; nếu source hiện tại không tạo ra file đó thì phải ghi bằng chứng và guard chống artifact cũ residue, không xoá dependency chưa chứng minh là không dùng.

**Rationale**:

- Quét publish local của App/Keeper/Owner/Bootstrap không tìm thấy file hoặc package reference nào khớp `onnx`.
- `dotnet list package --include-transitive` của App và Bootstrap cũng không liệt kê OnnxRuntime.
- Quét toàn cây `D:\Code\router-balancing` kể cả bin/obj ignored cũng không tìm thấy file OnnxRuntime.
- Người dùng đã chỉ định artifact thật: `D:\Program Files\Router Balancing\App` chứa `Microsoft.ML.OnnxRuntime.dll` (827.392 byte, SHA256 `1D8992A33E89D40B7387FF341912B77F214BEBB1A02AD8780D7CC8672B1F4A92`), `onnxruntime.dll` (21.734.352 byte, SHA256 `FF7F1B5BBCA3883CD6783E5B1C28D523B7EB121BFE52A02C37614EEBAA7A8808`) và `onnxruntime_providers_shared.dll` (52.160 byte, SHA256 `CCC6A6DAC63D1E3E5F525850BC248759727869D6D68E4DCCC4052C6FEDB4C374`).
- `router-balancing.deps.json` của bản cài 1.13.6 ghi rõ nguồn: `Microsoft.WindowsAppSDK.ML/1.8.2197`, thuộc graph `Microsoft.WindowsAppSDK/1.8.260529003` và `Microsoft.Maui.Controls/10.0.110`.
- Build local hiện tại trên branch này resolve `Microsoft.Maui.Controls/10.0.20` và `Microsoft.WindowsAppSDK/1.7.250909003`, nên publish local không chứa ba DLL này. Đây là version drift giữa artifact 1.13.6 và build hiện tại, không phải bằng chứng app source trực tiếp reference OnnxRuntime.
- Release workflow hiện chạy `dotnet workload install maui` không pin workload set, nên CI có thể recreate graph 10.0.110/WindowsAppSDK 1.8 và đưa ba DLL trở lại. Guard `*onnxruntime*` sẽ chặn release nếu điều đó xảy ra; hướng sửa cần pin/exclude một cách tái hiện được thay vì xoá file thủ công.

**Alternatives considered**:

1. **Thêm lệnh exclusion OnnxRuntime ngay**: có thể che vấn đề hoặc làm hỏng dependency thật chưa xác định.
2. **Bỏ qua vì local không tái hiện**: không đáp ứng bằng chứng người dùng báo cáo.
3. **Audit artifact + dependency graph + guard residue**: giữ đúng nguyên tắc không xoá thứ chưa chứng minh.

## Decision 5 — Guard package phải kiểm tra package cuối, không chỉ app build

**Decision**: Thêm forbidden-path và required-path guard vào quá trình dựng package component, chạy trước khi ghi manifest cuối và trước khi ZIP.

**Rationale**:

- Payload đến từ nhiều project; file thừa có thể phát sinh ở bất kỳ layer copy nào.
- Guard hiện tại chỉ chặn vài thư mục/ZIP, không chặn `vite-project`, development asset hoặc dependency đã loại bỏ.
- Manifest hash sau guard sẽ chứng minh package cuối đúng, không phải bản tạm.

**Alternatives considered**:

1. **Chỉ lint csproj**: không bắt được residue từ payload cũ hoặc workflow.
2. **Chỉ kiểm tra ZIP sau khi sign**: quá muộn, phải redo signature/manifest.
3. **Guard trong script package + test regression**: bắt được cả build mới lẫn artifact cũ.

## Decision 6 — Mục tiêu kích thước là gate có bằng chứng, không phải cam kết cảm tính

**Decision**: Guard sẽ có size budget do release này đo và chốt; spec giữ mục tiêu khởi đầu giảm tối thiểu 15% so với ZIP 1.13.6. Nếu không đạt vì runtime component bắt buộc, release phải ghi lý do và số đo thay vì âm thầm hạ gate.

**Rationale**:

- Ba component self-contained lặp runtime; đây là chi phí lớn nhưng không tự động là file thừa.
- Trim/gộp runtime có rủi ro cao hơn lợi ích và không nên làm chung với startup/icon cleanup.
- Mục tiêu 15% đủ cụ thể để buộc audit, nhưng vẫn giữ cửa quyết định dựa bằng chứng.
- Số đo local từ payload hiện tại: ZIP 293.090.588 byte, giảm 18.862.268 byte (-6,05%) so với baseline 311.952.856 byte; chưa đạt mục tiêu khởi đầu 15%.

**Alternatives considered**:

1. **Cam kết con số tuyệt đối**: dễ sai do MAUI/WinUI/runtime thay đổi.
2. **Không đặt mục tiêu**: không phân biệt tối ưu thật với build to thêm.
3. **Ngay lập tức trim toàn bộ component**: vượt phạm vi và tăng rủi ro regression.

## Rủi ro còn phải kiểm chứng bằng implementation

- `WinExe` có giữ đúng exit code/argument parsing cho `--restore` và các lệnh recovery hiện có hay không.
- Launcher `.cmd` trong layout cũ có còn được đường dẫn thực tế nào sử dụng không.
- Exclusion `vite-project` có đủ với Static Web Assets hay cần property/tách thư mục frontend.
- OnnxRuntime xuất hiện từ artifact nào; nếu là workload/dependency chuyển tiếp thì phải có quyết định riêng.
- Size budget sau khi loại file thật có đạt 15% hay không; nếu không, phải quyết định ghi rõ trước release.