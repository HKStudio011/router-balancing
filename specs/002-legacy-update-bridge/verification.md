# Verification: Legacy Update Bridge

## Released-binary acceptance

Tất cả scenarios dùng install roots và APPDATA/LOCALAPPDATA/state directories tạm, exact PID cleanup và test-only ECDSA key. Không dùng production AppData hoặc real provider quota.

Command template:

```powershell
dotnet "router balancing test/bin/Debug/net10.0/router balancing test.dll" --explicit on --filter-method "<method>"
```

| Scenario | Kết quả | Evidence |
|---|---|---|
| `LegacyV1124_BridgePackage_MigratesAndStableLaunches` | PASS (3m37s) | Released `v1.12.4` updater → nested `1.13.2-legacy` Committed, Owner healthy, UI detach giữ Owner, second stable launch không tạo Owner mới. |
| `LegacyV1124_NestedSignatureTamper_RollsBackReleasedHashes` | PASS (2m03s) | Outer signature hợp lệ, nested signature tamper bị từ chối; released `v1.12.4` hashes khôi phục, không Owner sót. |
| `LegacyV1124_OwnerFailure_RollsBackReleasedHashes` | PASS (4m20s) | Port bị chiếm làm Owner fail sau candidate creation; rollback hashes đúng. |
| `LegacyV1124_RestoreFailure_ReturnsRecoveryRequired` | PASS (4m38s) | Backup tamper làm restore fail; outcome `RecoveryRequired`, không giả `RolledBack`. |
| `LegacyV1124_BootstrapStartFailure_ManualRecoveryRestores` | PASS (1m06s) | Bootstrapper invalid làm launch fail; `LegacyRecovery.ps1` khôi phục đúng released hashes. |
| `LegacyV1124_PostCommitAppFailure_PreservesOwnerAndRetries` | PASS (2m52s) | Invalid App sau commit → `RecoveryRequired`, Owner vẫn healthy; thay App hợp lệ và stable retry Committed. |
| `GenerationalV1131Updater_BridgePackage_CommitsWithoutRunningBootstrap` | PASS (1m17s) | Shipped `v1.13.1` Updater stage outer `1.13.2`; current Owner/updater prepare → handoff `Committed`, root bootstrap không chạy. |
| `LegacyV1124_ManualFallback_Migrates` | PASS (2m03s) | `Invoke-LegacyBridgeMigration.ps1` với explicit bridge asset → nested Committed và Owner healthy. |

### Giới hạn evidence

- Shipped `v1.13.1` có elevation gate cũ dựa trên admin membership nên scenario tách **shipped Updater stage** và **current Owner/updater prepare**. Production post-publish acceptance vẫn cần kiểm lại bằng production-signed asset.
- `RestoreFailure` từng timeout trước khi có lifecycle logging; rerun với logging đạt `RecoveryRequired` đúng yêu cầu. Không tính timeout cũ là pass.
- `PostCommitAppFailure` cần PE-header guard để tránh native Windows launch dialog; regression `StartAsync_InvalidExecutable_FailsBeforeNativeLaunch` cũng pass.
- Hai explicit skips mặc định của suite vẫn là 10-minute grace và packaged updater smoke khi elevated.

## Package và process fixes được kiểm chứng

- Single-file bootstrapper chỉ chiếm root entrypoint/runtime files; PDB từ referenced Contracts bị loại khỏi payload, managed DLL bị cấm.
- Outer/nested identities và manifest hashes khác nhau; nested được ký trước khi outer manifest được tạo.
- Trailing separator trong `AppContext.BaseDirectory` được normalize bằng `Path.TrimEndingDirectorySeparator`.
- Debug-only release key override cho local acceptance; Release vẫn dùng pinned production key.
- Output redirection bị tắt riêng cho `--migrate-legacy` để Owner/Keeper không giữ reader threads; regression với long-lived child pass.
- Restore watcher chạy từ copied single-file executable và chỉ ghi `RolledBack` sau hash verification.
- `UnelevatedUpdateBroker` dùng `TOKEN_ELEVATION.TokenIsElevated`, xử lý admin deny-only đúng và vẫn fail-closed khi không đọc token được.

## Full verification

- Baseline trước implementation: **1769 passed / 0 failed / 2 explicit skips**.
- Final full .NET suite: **1792 passed / 0 failed / 10 explicit skips** (2m29s) sau khi focused rerun của baseline file-lock `HoldingCapacityTests` pass.
- Windows MAUI build: **0 warnings / 0 errors**; `FileVersion=1.13.1.0` tại commit `5b488a3`.
- Go test/vet: `go test ./...` và `go vet ./...` pass tại `sidecar/opencode-proxy` (cached rerun sau lỗi unlinkat test binary tạm thởi).
- Independent final review: **đang chờ T035**.
