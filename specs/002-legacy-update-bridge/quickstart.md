# Quickstart Validation: Legacy Update Bridge

## 1. Prerequisites

- Windows x64, .NET 10 SDK/MAUI workload, PowerShell 7 và GitHub CLI.
- Không dùng production `D:\Program Files\Router Balancing`, production AppData hoặc real provider quota.
- Released fixtures: `v1.12.4` ZIP/signature và `v1.13.1` ZIP/signature từ GitHub Releases.
- Mọi install roots, APPDATA, LOCALAPPDATA và state directories đều nằm dưới temp riêng cho test run.
- Không chạy song song hai test assemblies từ cùng output directory.

## 2. Baseline và unit/integration tests

```powershell
dotnet build "router balancing test/router balancing test.csproj" --nologo -v q
dotnet "router balancing test/bin/Debug/net10.0/router balancing test.dll" --max-threads 4
```

Focused areas:

```powershell
dotnet "router balancing test/bin/Debug/net10.0/router balancing test.dll" --filter-class "*LegacyMigrationBootstrapTests"
dotnet "router balancing test/bin/Debug/net10.0/router balancing test.dll" --filter-class "*LegacyGenerationMigrationTests"
dotnet "router balancing test/bin/Debug/net10.0/router balancing test.dll" --filter-class "*ReleaseWorkflowTests"
```

Expected:

- RED trước mỗi production change và GREEN sau change.
- Bootstrapper StableLaunch không gọi generation/migration process.
- `--defer-legacy-restore` giữ cleanup nhưng không launch root entrypoint.
- Outer/nested identities, signatures, manifest coverage và collisions đều được kiểm tra.

## 3. Package smoke

Chạy packaging script với pre-published App/Keeper/Owner, single-file bootstrapper và released `v1.12.4` backup vào output root tạm.

Expected:

- Outer root có bootstrapper EXE, runtimeconfig, hostfxr, `bundle.json`, App/Keeper/Owner và LegacyMigration package.
- Nested package có generation layout chuẩn và `<release>-legacy`.
- Mọi outer files đều nằm trong outer manifest; nested files đều nằm trong nested manifest.
- Outer root collisions nằm trong allowlist và có released backup hashes.
- Hai signatures verify bằng test key ở local smoke; production chỉ dùng pinned release key.
- Cùng output release ID bị từ chối khi khác manifest; cùng package retry được resume.

## 4. Released-binary acceptance

Chạy test explicit sau khi đã build bridge packages và cung cấp released fixture paths:

```powershell
dotnet "router balancing test/bin/Debug/net10.0/router balancing test.dll" --explicit on --filter-class "*LegacyReleasedUpdateAcceptanceTests"
```

### A. Legacy `v1.12.4` success

1. Copy released `v1.12.4` vào install root tạm.
2. Ghi hash toàn bộ entrypoint/runtime files và dùng APPDATA/LOCALAPPDATA mới.
3. Cho legacy updater xử lý outer package và bootstrapper chạy nested migration.
4. Chờ outcome và Owner/Keeper health.

Expected:

- `state=Committed`, `releaseId=<release>-legacy`.
- Launch record/package paths hợp lệ; new App `FileVersion` đúng.
- Owner vẫn sống sau UI detach; không process cũ/candidate sót ngoài committed set.
- Mở root entrypoint lần hai chain-load App, không stage hoặc tạo Owner mới.

### B. Generational `v1.13.1` success

1. Dùng shipped updater `v1.13.1` xử lý cùng outer package.
2. Chờ handoff hoàn tất theo packaged smoke hiện có.

Expected:

- `state=Committed`, `releaseId=<release>`.
- Migration bootstrap không tự chạy; Owner/public connection semantics giữ nguyên.

### C. Failure matrix

- Nested signature tamper: abort trước Owner side effect; released hashes được khôi phục.
- Owner failure sau candidate creation: exact candidate/Owner bị dừng và `RolledBack` chỉ ghi sau restore thành công.
- Restore failure: `RecoveryRequired`, không giả `RolledBack`.
- App launch failure sau commit: Owner/generation được giữ; second launch retry thành công.
- Bootstrapper start failure: `LegacyRecovery.cmd` khôi phục released hashes.
- Invalid committed record: `RecoveryRequired`, không tự migrate lại.

Mọi scenario chỉ dừng exact PIDs từ outcome/process handles và không dùng production data.

## 5. Full verification trước release

```powershell
dotnet build "router-balancing/router-balancing.csproj" -f net10.0-windows10.0.19041.0 --nologo -v q
go test ./...   # từ sidecar/opencode-proxy
go vet ./...    # từ sidecar/opencode-proxy
```

- Full .NET suite không failed; explicit acceptance được ghi riêng, không tính skip là pass.
- Windows build 0 errors; shipped App có đúng FileVersion.
- Independent review sạch Critical/Important findings.

## 6. Post-publish

Tải outer ZIP, outer `.sig` và `SHA256SUMS.txt` từ release thật.

- Verify outer digest, signature và provenance.
- Extract outer, verify nested signature/manifest và mọi hashes.
- Chạy lại legacy và generational acceptance bằng downloaded artifact trên temp roots mới.
- Ghi package size, release identities, process outcomes và mọi giới hạn vào `verification.md`.
