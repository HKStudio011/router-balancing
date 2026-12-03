# Verification: Legacy Update Bridge

## Released-binary acceptance

Tất cả scenarios dùng install roots và APPDATA/LOCALAPPDATA/state directories tạm, exact PID cleanup và test-only ECDSA key. Không dùng production AppData hoặc real provider quota.

Command template:

```powershell
dotnet "router balancing test/bin/Debug/net10.0/router balancing test.dll" --explicit on --filter-method "<method>"
```

| Scenario | Kết quả | Evidence |
|---|---|---|
| `LegacyV1124_BridgePackage_MigratesAndStableLaunches` | PASS (5m33s, launch-state GREEN) | Released `v1.12.4` updater → nested `1.13.2-legacy` Committed, Owner healthy, default App `OwnerControlClientFactory.GetStatus` authenticated thành công trong isolated state, UI detach giữ Owner và second stable launch không tạo Owner mới. |
| `LegacyV1124_NestedSignatureTamper_RollsBackReleasedHashes` | PASS (2m03s) | Outer signature hợp lệ, nested signature tamper bị từ chối; released `v1.12.4` hashes khôi phục, không Owner sót. |
| `LegacyV1124_OwnerFailure_RollsBackReleasedHashes` | PASS (4m20s) | Port bị chiếm làm Owner fail sau candidate creation; rollback hashes đúng. |
| `LegacyV1124_RestoreFailure_ReturnsRecoveryRequired` | PASS (4m38s) | Backup tamper làm restore fail; outcome `RecoveryRequired`, không giả `RolledBack`. |
| `LegacyV1124_BootstrapStartFailure_ManualRecoveryRestores` | PASS (1m06s) | Bootstrapper invalid làm launch fail; `LegacyRecovery.ps1` khôi phục đúng released hashes. |
| `LegacyV1124_PostCommitAppFailure_PreservesOwnerAndRetries` | PASS (2m52s) | Invalid App sau commit → `RecoveryRequired`, Owner vẫn healthy; thay App hợp lệ và stable retry Committed. |
| `GenerationalV1131Updater_BridgePackage_CommitsWithoutRunningBootstrap` | PASS (3m41s, sau Keeper drain fix) | Shipped `v1.13.1` Updater stage outer `1.13.2`; current Owner/updater prepare → handoff `Committed`, root bootstrap không chạy. |
| `LegacyV1124_ManualFallback_Migrates` | PASS (2m03s) | `Invoke-LegacyBridgeMigration.ps1` với explicit bridge asset → nested Committed và Owner healthy. |
| `OwnerStartupFailure_RetiresInitialKeeperAndOwner` | PASS (1m03s, sau Keeper drain fix) | Trước fix tái hiện Owner kẹt sau `KeeperStarted`; sau khi Owner drain Keeper stdout/stderr, invalid-port startup exit và exact Keeper/Owner cleanup đạt. |

### Giới hạn evidence

- Shipped `v1.13.1` có elevation gate cũ dựa trên admin membership nên scenario tách **shipped Updater stage** và **current Owner/updater prepare**. Production post-publish acceptance vẫn cần kiểm lại bằng production-signed asset.
- `RestoreFailure` từng timeout trước khi có lifecycle logging; rerun với logging đạt `RecoveryRequired` đúng yêu cầu. Không tính timeout cũ là pass.
- `PostCommitAppFailure` cần PE-header guard để tránh native Windows launch dialog; regression `StartAsync_InvalidExecutable_FailsBeforeNativeLaunch` cũng pass.
- Hai explicit skips mặc định của suite vẫn là 10-minute grace và packaged updater smoke khi elevated.
- Combined run 10 scenarios trước Keeper drain fix là **7 pass / 3 fail** (`PostCommitAppFailure`, main stable launch và `OwnerStartupFailure`). Sau fix, main stable launch và `OwnerStartupFailure` được rerun riêng và PASS; không gán kết quả này cho toàn bộ matrix mà chưa combined rerun.
- Theo Scope Clarification 2026-12-03, gate cuối ưu tiên đường update thành công; các finding ngoài đường này là accepted residual, không phải evidence đã sửa.
- Chưa có production-signed bridge asset nên outer/nested production hashes, package size và post-publish provenance/acceptance vẫn là release gate. Test packages tạm và test-only ECDSA key không thay thế evidence này.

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
- Final full .NET suite sau Keeper drain fix: **1810 passed / 0 failed / 12 explicit skips** (3m23s). Gồm 10 released-binary acceptance tests được skip mặc định và chạy riêng theo evidence ở trên, một 10-minute grace test và một packaged smoke test.
- Windows MAUI build: **0 warnings / 0 errors**; `FileVersion=1.13.1.0` tại commit `5b488a3`.
- Go test/vet: `go test ./...` và `go vet ./...` pass tại `sidecar/opencode-proxy` (cached rerun sau lỗi unlinkat test binary tạm thởi).
- Independent final review: **đã chạy** tại `358283e`; verdict `No` trước Scope Clarification. Success-path blocker được sửa và các residual còn lại được người dùng chấp nhận theo danh sách dưới đây.
- Spec Kit convergence: **converged theo Scope Clarification 2026-12-03**; 18 FR, 6 SC, 8 acceptance scenarios, 8 edge cases và 12 plan decisions đã đối chiếu; không có actionable gap mới trong scoped gate.

## Independent review remediation

- Owner startup failure retire initial Keeper bằng exact PID/start-time; rollback cũng await Owner process tree. Acceptance kiểm cả Owner và Keeper đã exit.
- Metadata/path failures nằm trong cùng pre-commit restore boundary, kể cả khi release identity chưa tin được.
- Migration health dùng authenticated gRPC với expected `ReleaseId`, process-lifetime checks và bounded retries; public `/health` không còn là commit evidence.
- File-share migration lock serialize decision/commit/rollback và stable launch, tránh hai bootstrapper rollback lẫn nhau mà không gặp thread-affinity của named mutex.
- Released `v1.12.4` ZIP/signature được verify trước extraction; publisher yêu cầu exact `FileVersion=1.12.4.0` và actual root-collision backups.
- Restore/manual recovery có last-resort logs khi outcome store lỗi.
- `OwnerControlService` trả `ReleaseId` của ingress generation để health không chấp nhận stale Owner/service.
- Keeper startup blocker được reproduce bằng trace dừng sau `KeeperStarted`; Owner hiện drain Keeper stdout/stderr ngay khi start, tránh full pipe chặn handshake.
- Launch-state regression RED đúng `Owner is offline and launch settings are missing` tại factory line 74. Sau khi App factory/update launcher/scripts dùng shared state resolver, main scenario GREEN với authenticated App `GetStatus`; Keeper/DB startup traces được giữ để chẩn đoán cold-start không ổn định.

## Accepted residuals theo quyết định phạm vi 2026-12-03

Independent review ở `358283e` trả **Ready to merge: No** trước khi người dùng thu hẹp release gate về đường chuyển tiếp một lần chạy/update thành công. Các mục sau được chấp nhận là residual, **không tuyên bố đã sửa**:

- TOCTOU giữa restore-pending check và zero-timeout lock acquisition.
- Long-lived Owner có thể giữ stdout/stderr pipes sau updater exit và ảnh hưởng một số handoff failure paths sau bridge.
- Lỗi journal write cuối có thể đi nhầm vào rollback sau committed launch record.
- Post-commit launch logging có thể làm mất release/generation metadata trong recovery outcome khi chính log path lỗi.
- `PostCommitAppFailure` trong combined run trước Keeper fix timeout ở stable retry; chưa có combined rerun sau fix và không được tính là PASS mới.
