# Implementation Plan: Startup và Vệ Sinh Package

**Branch**: `004-startup-package-hygiene` | **Date**: 2026-12-25 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification đã được phê duyệt từ `specs/004-startup-package-hygiene/spec.md`; “fast start” đã được người dùng xác nhận là root entry point.

## Summary

Release 1.13.7 sẽ sửa root entry point để không hiện terminal, gắn icon hiện có cho root exe, và làm package chỉ chứa thành phần cần thiết. Hướng đi là thay đổi nhỏ tại điểm gốc: root bootstrapper chuyển sang GUI subsystem, App project loại `vite-project` khỏi publish output, còn `publish-component-package.ps1` nhận responsibility kiểm tra package cuối bằng forbidden/required rule và size evidence. Không thay proxy, provider, update semantics, database schema hoặc UI.

## Technical Context

**Language/Version**: C# / .NET 10; PowerShell 7 cho packaging; xUnit cho regression.

**Primary Dependencies**: .NET MAUI Blazor Hybrid, Windows Forms/WinUI hiện có, `RouterBalancing.LegacyMigrationBootstrap`, `publish-component-package.ps1`, GitHub release workflow.

**Storage**: SQLite hiện có không đổi. Artifact làm việc: file package, `bundle.json`, `component-manifest.json`, registry Run key và log chẩn đoán hiện có.

**Testing**: xUnit hiện có (`ComponentPackageTests`, `ReleaseWorkflowTests`, `ProjectTopologyTests`, startup/update acceptance) + PE/subsystem check + package smoke từ payload thật.

**Target Platform**: Windows x64 unpackaged, `net10.0-windows10.0.19041.0`.

**Project Type**: Desktop app + root bootstrapper + component package/release tooling.

**Performance Goals**: Root launch không để terminal; package giảm ít nhất 15% so với ZIP 1.13.6 nếu bằng chứng cho thấy an toàn; không làm chậm startup hiện có đáng kể.

**Constraints**: Không đổi hành vi proxy/provider/dataset/update; không cắt runtime cần thiết; không xoá dependency chưa chứng minh là không dùng; không tạo worktree; TDD cho behavioral change.

**Scale/Scope**: Một release patch; 4 component payload; không migration; không API mới.

## Constitution Check

`.specify/memory/constitution.md` vẫn là template chưa điền, nên không có project-specific gate nào ngoài AGENTS. Áp dụng các ràng buộc hiện có:

- TDD/RED–GREEN cho thay đổi hành vi khởi động và packaging.
- Giải pháp nhỏ nhất, tái sử dụng script/entry point hiện có.
- Không secret/prompt trong log; diagnostic phải redact.
- Build/test xanh trước khi claim hoàn thành.
- Không tự promote release; release decision là của người dùng.

**Gate**: PASS. Không có vi phạm cần complexity tracking.

## Project Structure

### Documentation (this feature)

```text
specs/004-startup-package-hygiene/
├── spec.md
├── plan.md
├── research.md
├── data-model.md
├── quickstart.md
├── checklists/requirements.md
└── contracts/
    ├── root-entrypoint.md
    ├── package-hygiene.md
    └── startup-registration.md
```

### Source Code (repository root)

```text
src/RouterBalancing.LegacyMigrationBootstrap/
├── RouterBalancing.LegacyMigrationBootstrap.csproj  # WinExe + ApplicationIcon
└── Program.cs                                       # failure channel thay terminal nếu cần

router-balancing/
└── router-balancing.csproj                          # loại vite-project khỏi default/static web assets

scripts/
└── publish-component-package.ps1                    # forbidden/required guard + size evidence

.github/workflows/
└── release.yml                                      # gọi guard/ghi size evidence trước upload

router balancing test/
├── Contracts/ProjectTopologyTests.cs                # root entrypoint subsystem/icon contract
├── Update/ComponentPackageTests.cs                  # package guard RED/GREEN
└── Update/ReleaseWorkflowTests.cs                   # workflow gọi guard đúng thứ tự
```

**Structure Decision**: Không tạo project mới. Root bootstrapper đã là entry point thật; guard đặt tại script đóng gói hiện có để cover cả release và acceptance workflow. Nếu legacy bridge còn được dùng, cùng rule set được gọi từ `publish-legacy-bridge.ps1` thay vì copy logic.

## Evidence hiện có

- Root bootstrap publish hiện có PE subsystem **CUI (3)**; App publish subsystem **GUI (2)**. Đây là nguyên nhân trực tiếp của terminal khi mở root exe.
- App publish local chứa `vite-project/package.json`, `package-lock.json`, `tsconfig.json`; các file này đến từ default/static web asset items của SDK, không phải output runtime cần thiết.
- Người dùng xác nhận build có **3 DLL OnnxRuntime**; quét App/Keeper/Owner/Bootstrap publish hiện tại chưa tìm thấy. Release phải truy vết đúng 3 DLL trong artifact thật trước khi loại dependency nào.
- Size giải nén local: App 344.432.497 B; Keeper 121.495.757 B; Owner 121.660.208 B; Bootstrap 114.203.912 B. ZIP release 1.13.6 baseline: 311.952.856 B.
- `publish-component-package.ps1` hiện chỉ cấm `Generations`, `LegacyMigration`, `LegacyBackup` và ZIP nested; chưa có forbidden artifact rule hoặc size budget.

## Implementation phases

### Phase 0 — Reproduce and baseline gate

Mục tiêu: có bằng chứng trước khi sửa.

1. Chạy publish local cho App/Keeper/Owner/Bootstrap và lưu danh sách file/largest files.
2. Đọc PE subsystem của root exe và App exe.
3. Xác nhận `vite-project` xuất hiện từ MSBuild item nào và file nào được copy.
4. Yêu cầu/lấy artifact nơi người dùng thấy OnnxRuntime; nếu không tái hiện được từ source hiện tại, ghi rõ và chỉ thêm guard chống residue, không xoá dependency.
5. Chạy test hiện có liên quan để có baseline xanh.

**Gate**: có baseline size, subsystem, artifact list và nguyên nhân `vite-project`; chưa sửa production khi chưa reproduce.

### Phase 1 — Root entry point headless và icon (US1, US2)

Mục tiêu: root exe không cấp terminal và có icon đúng.

1. Viết RED trong `ProjectTopologyTests`/test phù hợp yêu cầu root bootstrap dùng Windows GUI subsystem và application icon trỏ tới `appicon.ico` hiện có.
2. Đổi `RouterBalancing.LegacyMigrationBootstrap.csproj` sang `WinExe` và link `ApplicationIcon` tới icon hiện có; không tạo icon mới.
3. Rà `Program.cs`/orchestrator: giữ exit code, `--restore`, log file và outcome. Thay các điểm chỉ dựa vào console thành kênh diagnostic hiện có; nếu lỗi trước App ready có thể im lặng, thêm thông báo MessageBox hoặc file path rõ ràng theo contract.
4. Audit `StartupRegistration` và launcher `.cmd`: stable layout phải trỏ root exe; layout cũ không được đưa terminal trở lại trong đường khởi động được hỗ trợ.
5. Chạy focused test, publish lại và kiểm tra PE subsystem = GUI; mở thực tế để xác nhận không có terminal.

**Gate**: success launch không terminal; failure launch có kênh nhìn được/log; icon đúng; recovery contract không đổi.

### Phase 2 — Loại `vite-project` khỏi App output (US3)

Mục tiêu: publish không mang development asset.

1. Viết RED assertion trong package/publish test: output không được chứa `vite-project/**`.
2. Trong `router-balancing.csproj`, remove `vite-project/**` khỏi default `None`/`Content`/static web asset items theo cơ chế SDK thực tế đã reproduce; ưu tiên exclusion cục bộ, không move thư mục frontend.
3. Chạy frontend build hiện tại để bảo đảm `wwwroot/build` không đổi ngoài ý muốn.
4. Publish lại App và xác nhận không còn `vite-project`.

**Gate**: App output sạch; `npm run build` trong `vite-project` vẫn chạy; UI asset không regression.

### Phase 3 — Package hygiene guard và size evidence (US3)

Mục tiêu: package cuối không chứa artifact bị cấm và có số đo thật.

1. Viết RED trong `ComponentPackageTests` cho forbidden `vite-project`, `node_modules`, `*onnxruntime*`, nested package và required entry thiếu.
2. Thêm rule set dùng chung trong `publish-component-package.ps1`; nếu `publish-legacy-bridge.ps1` còn được workflow dùng, gọi cùng rule set thay vì copy.
3. Guard chạy trước khi ghi manifest cuối; vi phạm phải fail và nêu đường dẫn/reason.
4. Thêm size report: bytes, file count, manifest entry count, dung lượng component và so sánh baseline 1.13.6.
5. Cập nhật `ReleaseWorkflowTests` để workflow gọi guard trước sign/manifest/ZIP và ghi evidence.
6. Nếu target giảm 15% không đạt vì runtime self-contained bắt buộc, dừng và đưa decision có số đo cho người dùng; không âm thầm hạ gate.

**Gate**: package sạch pass; artifact bị cấm fail; manifest khớp disk; size evidence được ghi.

### Phase 4 — OnnxRuntime traceability

Mục tiêu: tìm ra nguồn của **3 DLL OnnxRuntime** người dùng xác nhận có trong build.

1. Xác định artifact/đường dẫn build chứa 3 DLL; đối chiếu tên file, version, hash và component chứa chúng.
2. Trace bằng dependency graph, NuGet asset và MSBuild binary log từ artifact đó.
3. Chỉ loại bỏ khi chứng minh không thành phần nào dùng; nếu là workload/dependency chuyển tiếp cần thiết, ghi exemption có bằng chứng.
4. Thêm forbidden guard cho `onnxruntime*.dll` và asset liên quan chỉ sau khi biết nguyên nhân; guard phải có cơ chế exemption có kiểm soát nếu sau đó chứng minh cần giữ.
5. Nếu local/CI vẫn không tái hiện, ghi evidence và yêu cầu artifact/log cụ thể; không xoá mù.

**Gate**: 3 DLL được trace đến nguồn hoặc có ghi chú “chưa tái hiện + guard chống residue”; không có exclusion không bằng chứng.

### Phase 5 — Full verification và convergence

1. Chạy focused tests: package, topology, startup registration, legacy bootstrap.
2. Chạy full serial suite và Windows Release build.
3. Đóng package thật, đo lại, chạy smoke App/Owner/Keeper + fake request.
4. Kiểm tra root launch, start-with-Windows, recovery failure channel.
5. Review thay đổi; security audit chỉ nếu packaging/signature path thay đổi ngoài guard/script đã thống nhất.
6. Cập nhật release notes với size thật, thành phần loại bỏ, limitation.
7. `/speckit.analyze` và `/speckit.converge`; release decision riêng cho người dùng.

## Risk và trade-off

- `WinExe` có thể làm mất console output vốn dùng để chẩn đoán; giảm rủi ro bằng log file hiện có và failure channel rõ ràng.
- Đổi subsystem có thể ảnh hưởng tooling gọi bootstrapper với console redirect; phải regression `--restore` và recovery watcher.
- Exclusion `vite-project` có thể bị SDK layer khác ghi đè; phải kiểm tra MSBuild item và publish output thật, không chỉ sửa tên property.
- OnnxRuntime chưa tái hiện; không được loại dependency mà chưa có artifact/nguyên nhân.
- Size 15% có thể không đạt chỉ từ artifact thừa vì runtime self-contained lặp giữa các component; đây là quyết định có bằng chứng, không tự cắt runtime.
- Legacy bridge path có thể mang logic riêng; nếu còn được dùng phải dùng cùng guard để tránh hai tiêu chuẩn.

## Deferred

- Tách UI/Core theo template.
- Redesign giao diện/hình nền.
- Observability/stats changes.
- CLI/headless mode.
- Provider/proxy changes.
- .NET 11.
- Import/export database mã hóa.

Các mục trên thuộc release riêng đã duyệt trong lộ trình; không kéo vào 1.13.7.