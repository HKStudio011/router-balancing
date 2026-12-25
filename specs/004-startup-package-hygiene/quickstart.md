# Quickstart Validation: Startup và Vệ Sinh Package

Mục tiêu: xác minh root entry point không hiện terminal, có icon, package không chứa artifact bị cấm và dung lượng được đo thật.

## Preconditions

- Windows x64, PowerShell 7+, .NET SDK 10 có MAUI workload.
- Repo sạch tại branch `004-startup-package-hygiene`.
- Không dùng production AppData cho acceptance; dùng thư mục runtime/app data tạm.

## 1. Baseline và dependency audit

```powershell
dotnet restore router-balancing/router-balancing.csproj
dotnet list router-balancing/router-balancing.csproj package --include-transitive
dotnet list src/RouterBalancing.LegacyMigrationBootstrap/RouterBalancing.LegacyMigrationBootstrap.csproj package --include-transitive
```

Kỳ vọng:

- Ghi lại baseline package `1.13.6`: 311.952.856 byte.
- Xác định chính xác 3 DLL OnnxRuntime người dùng báo cáo có trong build: tên file, version, hash và component chứa chúng.
- Xác nhận OnnxRuntime có xuất hiện trong dependency graph hay không. Nếu local không tái hiện, phải truy vết artifact build thật trước khi loại dependency nào.

## 2. Publish từng component

```powershell
dotnet publish router-balancing/router-balancing.csproj -f net10.0-windows10.0.19041.0 -c Release -r win-x64 --self-contained -p:UseMonoRuntime=false -o <TEMP>/publish-app
dotnet publish src/RouterBalancing.Keeper/RouterBalancing.Keeper.csproj -c Release -r win-x64 --self-contained -o <TEMP>/publish-keeper
dotnet publish src/RouterBalancing.SocketOwner/RouterBalancing.SocketOwner.csproj -c Release -r win-x64 --self-contained -o <TEMP>/publish-owner
dotnet publish src/RouterBalancing.LegacyMigrationBootstrap/RouterBalancing.LegacyMigrationBootstrap.csproj -c Release -r win-x64 --self-contained -o <TEMP>/publish-bootstrap
```

Kỳ vọng:

- App output không còn `vite-project/`.
- Root bootstrap exe có PE subsystem GUI, không phải CUI.
- Không có `onnxruntime` trừ khi có quyết định exemption có bằng chứng.

## 3. Đóng package và chạy hygiene guard

```powershell
./scripts/publish-component-package.ps1 `
  -ReleaseId <VERSION> `
  -OutputRoot <TEMP>/package-root `
  -AppSource <TEMP>/publish-app `
  -KeeperSource <TEMP>/publish-keeper `
  -OwnerSource <TEMP>/publish-owner `
  -BootstrapperSource <TEMP>/publish-bootstrap
```

Kỳ vọng:

- Package cuối có đủ required entry.
- Forbidden rule làm lệnh thất bại và nêu đường dẫn vi phạm.
- `bundle.json`/`component-manifest.json` hash khớp disk sau guard.

## 4. Đo kích thước

```powershell
$package = "<TEMP>/package-root/package"
Get-ChildItem $package -File -Recurse | Measure-Object Length -Sum
Compress-Archive -Path "$package/*" -DestinationPath "<TEMP>/router-balancing-<VERSION>-win.zip"
Get-Item "<TEMP>/router-balancing-<VERSION>-win.zip" | Select-Object Length
```

Kỳ vọng:

- Ghi bytes, file count, manifest entry count và so sánh với 311.952.856 byte.
- Mục tiêu spec: giảm tối thiểu 15%; nếu không đạt, phải có decision được duyệt trước release.

## 5. Khởi động thực tế

1. Giải nén package vào thư mục sạch.
2. Double-click root `router-balancing.exe`.
3. Quan sát toàn bộ thời gian khởi động: không được có cửa sổ terminal.
4. Chờ App ready và gửi request qua fake provider.
5. Đóng app; không được còn terminal mồ côi.
6. Bật start-with-Windows, đăng nhập lại và lặp lại kiểm tra.

## 6. Lỗi khởi động

- Tạo tình trạng payload/runtime thiếu hợp lệ để App không ready.
- Kỳ vọng: có thông báo hoặc file chẩn đoán trỏ được; không dựa vào terminal.
- Recovery `--restore` vẫn chạy đúng và ghi outcome hiện có.

## 7. Test tự động tối thiểu

```powershell
dotnet test "router balancing test/router balancing test.csproj" --filter "ComponentPackageTests|ReleaseWorkflowTests|ProjectTopologyTests|StartupRegistration"
```

Sau đó chạy full suite trước release decision.