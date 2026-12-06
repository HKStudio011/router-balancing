# Verification: Legacy Update Bridge

## Simulated update request acceptance — 2026-12-06

- Sau incident UI loading, ngưởi dùng đã xóa release `v1.13.5`; các signed-release outcomes trước đây là lịch sử, không phải production-ready evidence hiện tại. `releases/latest` được kiểm lại vẫn là **`v1.12.4`**.
- Standalone request run `47657577707` **PASS**: published App `FileVersion=1.13.5.0`, fake client → Owner/Keeper → fake HTTP provider trả HTTP 200 và `GENERATIONAL_REQUEST_OK`; đúng một upstream call, auth/path/model đúng, Owner còn sống, `succeeded: 1`, `failed: 0`, `skipped: 0`. Evidence root: `C:\Users\trucn\AppData\Local\Temp\opencode\generational-request-47657577707`.
- Simulated update run `47671041801` **PASS cả regression request và update scenario**. Released `v1.12.4` updater cài dual-format test-signed package, outcome `Committed=1.13.5-legacy`, App `1.13.5.0` PID `4492` và một Owner còn sống sau request. Client nhận HTTP 200/marker đúng; fake provider nhận đúng một request với auth/path/model đúng. Cả hai scenarios đều `succeeded: 1`, `failed: 0`, `skipped: 0`.
- Package simulation **502,472,077 bytes**, SHA-256 `bf206ceeadb667dd9875b29d5b5a4a374f6d7c444acf23518913f5220a652589`; chỉ ký bằng ephemeral test key, không phải production-signed artifact. Evidence root: `C:\Users\trucn\AppData\Local\Temp\opencode\generational-request-47671041801`.
- Kết quả chứng minh **released updater + migration + non-stream request sau update** trên clean runner. Không kiểm UI-loading readiness, không dùng production AppData/provider quota, không tạo/promote release và không mở auto-update.

## Production incident 2026-12-06 — `v1.13.4` bị thu hồi sau update thật

- `v1.13.4` từng bị promote full/latest nhưng ngưởi dùng báo update thật từ `v1.12.4`: console update hiện rồi tắt, App không tự start, manual start/rollback fail và phải reinstall. Release đã chuyển lại **prerelease**, `releases/latest` đã về `v1.12.4`.
- Acceptance cũ chỉ direct updater/package nên đã bỏ sót đường `InstallUpdateAsync`. Test mới gọi released Core `InstallUpdateAsync`, driver exit để updater chờ parent, rồi bắt App mới healthy và authenticated control-plane.
- Run `47621775965` **PASS cả ba scenarios**: direct success/stable, released `InstallUpdateAsync` → `Committed=1.13.4-legacy` + App PID `2988` healthy, rollback → `RolledBack` + legacy PID `4900`. Mỗi scenario `succeeded: 1`, `skipped: 0`. Evidence root: `C:\Users\trucn\AppData\Local\Temp\opencode\v1134-install-acceptance-47621775965`.
- Đây là evidence package hoạt động trên clean runner, **không phải bằng chứng mọi production state được xử lý**. Trên máy ngưởi dùng vẫn có `owner-launch.json`/`current-generation.json` trỏ `1.13.0-legacy` và `legacy-bootstrap-result.json` báo `Another legacy migration is still running`. Cần reproduction cho stale/concurrent state trước khi đề xuất promote lại.
- `releases/latest` vẫn là `v1.12.4`; không tự promote `v1.13.4` trở lại.
- T063 root cause: `StableLaunchResolver` trả `RecoveryRequired` khi generation cũ không còn, chặn cả migration mới. RED `Migrate_MissingCommittedGeneration_QuarantinesStaleStateAndMigrates` trả exit 1 trước fix. Sau `MissingGeneration` flag + metadata validation + quarantine, test đạt migration `Committed`, giữ DB và stale record trong quarantine. Partial generation vẫn `RecoveryRequired`, không tự migrate.
- Focused: `LegacyMigrationBootstrapTests` **24/24**, `StableLaunchResolverTests` **5/5**, `LegacyRecoveryTests` **7/7**. Full serial suite trước `v1.13.5` version bump: **1829 passed / 0 failed / 17 skipped** (6m17s).
- `v1.13.5` Release build **0 warnings / 0 errors**, actual `FileVersion=1.13.5.0`, `ApplicationDisplayVersion=1.13.5`. OCR Delegate preview/rule cho `ead96fb..d85218a` và host review không có finding mới.
- `v1.13.5` workflow `47637313979` success. Outer ZIP **547,605,011 bytes**, SHA-256 `7f233f8a84218f8a052b5816dc27504cc043fa1078da646062b8a0dbbfa019d5`; nested **257,557,619 bytes**, SHA-256 `69f0b126a8d1f8da6f8fd2752325df84843eede9d99df17c6119560d7053ee14`. Outer/nested signatures và attestation verified; identities `1.13.5`/`1.13.5-legacy`, App `FileVersion=1.13.5.0`. Evidence root: `C:\Users\trucn\AppData\Local\Temp\opencode\v1135-release-47637313979`.
- Production run `47642907059` **PASS cả bốn scenarios**: direct success/stable, `InstallUpdateAsync` (`Committed`, PID `5208`), stale `1.13.0-legacy` missing generation (`Committed`, PID `4944`), rollback (`RolledBack`, legacy PID `4516`). Tất cả `succeeded: 1`, `skipped: 0` và cùng outer hash `7f233f8a…`. Evidence root: `C:\Users\trucn\AppData\Local\Temp\opencode\v1135-acceptance-47642907059`.
- `v1.13.5` vẫn prerelease và latest `v1.12.4`; cần PR/merge checks và quyết định promote riêng.

## Production incident 2026-12-05 — release gate đang BLOCKED

- Ngưởi dùng thu hồi các release `1.13+`; `v1.13.3` không còn được chấp nhận là production-ready và `releases/latest` được giữ ở `v1.12.4`.
- Evidence dưới đây là **lịch sử**, không chứng minh full auto-update: chưa có released `v1.12.4` download package ~547 MB qua network thật tới updater/App mới, và chưa có App `v1.12.4` usable sau rollback.
- Production incident còn `owner-launch.json` trỏ generation đã mất và outcome `RecoveryRequired`; ngưởi dùng phải xóa/cài lại `v1.12.4`. Vì vậy rollback/recovery trước đây **FAILED**, kể cả khi hash restore hoặc process `Start` từng PASS.
- Các dòng `RolledBack` ở evidence cũ chỉ chứng minh file/process boundary đã test lúc đó, không chứng minh UI/proxy usable. Chúng không thỏa release gate mới.
- Không tạo release/version mới cho tới khi T050–T055 và Spec Kit Production Incident Addendum 2026-12-05 hoàn tất.

## Incident remediation evidence — 2026-12-05

- **Đính chính root-cause hypothesis:** custom handler không tái tạo network cancellation nên test đầu PASS giả. Thay bằng `HttpListener`/TCP loopback thật, response gửi 6 chunk có byte mới trong khoảng 240 ms với `HttpClient.Timeout=100 ms` vẫn hoàn tất trên code cũ. Không có evidence rằng timeout tổng 100 giây cắt body đang tiến triển; không sửa production dựa trên hypothesis đó. Production network acceptance vẫn bắt buộc.
- Premature EOF RED đúng `Assert.Null` nhận non-null path; sau exact `Content-Length`/overall byte check thì GREEN. Idle sau byte đầu RED vì operation vẫn `WaitingForActivation` sau 500 ms; `IdleWatchdogStream` làm operation kết thúc đúng ngưỡng test.
- Caller cancellation và `UpdateCoordinator.CancelUpdate` RED trước khi token được truyền; UI diagnostics RED vì chỉ có `no zip file returned`. Sau propagation, token cancel network read và error expected/received được log.
- Range resume RED: connection đóng sau 3 byte trả `null`, không có retry. Sau implementation: request hai dùng `Range: bytes=3-` + `If-Range: "v1"`, nhận đúng `206` và ghép payload. Server ignore Range trả `200` thì restart; ETag đổi giữa `206` thì bỏ partial và request ba không có Range.
- Focused verification tuần tự: `GitHubAppUpdateServiceTests` **22 passed / 0 failed**, `UpdateCoordinatorTests` **16 / 0**, `UpdateCheckServiceTests` **7 / 0**. Một lần chạy build song song gặp CS2012 file lock; lệnh tuần tự rerun GREEN và là evidence được dùng.
- Recovery RED→GREEN: PowerShell `-NoLaunch` đổi từ giả `RolledBack` sang `FilesRestored`; automatic watcher/manual script quarantine đúng 5 launch/role files dưới `legacy-rollback-state`, giữ `router-balancing.db` và truyền `ROUTER_BALANCING_DATA_DIRECTORY`.
- Legacy readiness RED: fake readiness failure vẫn bị outcome `RolledBack`; manual fixture App chưa mở listener cũng bị báo thành công. Sau fix, C# dùng Windows TCP table và PowerShell dùng `Get-NetTCPConnection` để chỉ probe `/health` trên listener thuộc PID vừa start. Fixture `HttpListener` ban đầu không hợp lệ vì HTTP.sys giữ socket; `TcpListener` fixture chứng minh đúng PID ownership.
- Journal boundary RED bằng directory tại journal path sau launch record: code cũ throw và vào rollback; code mới hoàn tất `Completed`, giữ owner-launch và không gọi restore.
- Updater/bootstrap builds: **0 warnings / 0 errors**. Full suite lần đầu **1823 passed / 1 failed / 13 skipped** do `StreamLoopTests.RunStreamLoop_PendingEventOverOneMiB_ThrowsUpstreamStreamDied` timeout; focused test pass. Full rerun **1824 passed / 0 failed / 13 skipped** (1m52s).
- Windows MAUI build `net10.0-windows10.0.19041.0`: **0 warnings / 0 errors**. OCR Delegate preview/rule đã chạy cho `4840624..37836c5`; host review các production files không có finding mới đủ evidence. Điều này không vượt qua được released-binary failures bên dưới.
- Released `LegacyV1124_OwnerFailure_RollsBackReleasedHashes`: **FAILED / BLOCKED** sau 7m40s. App `v1.12.4` thật exit `0` trước health, outcome `RecoveryRequired`. Production App đang chạy PID `5472` từ `D:\Program Files\Router Balancing\router-balancing.exe`; released App dùng global single-instance mutex và `Environment.Exit(0)` khi mutex đã tồn tại. Ngưởi dùng chọn **giữ App production**, nên không rerun được isolated rollback acceptance và không kill process.
- Released `LegacyV1124_BridgePackage_MigratesAndStableLaunches`: **FAILED** sau 5m41s. Migration đạt `Committed` và Owner/App control-plane checks đã qua, nhưng stable launcher timeout 30 giây ở `AppStartRequested`, chưa thấy `ProcessStarted` cho stable App trong trace. Nguyên nhân chưa được xác định; không gọi là flake hay production PASS.
- Không có production-signed network download → update → rollback acceptance mới; T055 vẫn **BLOCKED**, release gate full/latest vẫn đóng.
- `v1.13.4` identities đã cập nhật outer/nested và App `Version=1.13.4.0`, `ApplicationDisplayVersion=1.13.4`. Readiness test được sửa để dùng child PID riêng sau khi parallel test host listener làm nó return sai.
- Parallel full runs có các timeout di chuyển giữa nhiều test tích hợp; không bỏ qua failures. Full rerun bằng `router balancing test.dll --parallel none` đạt **1824 passed / 0 failed / 13 skipped** (12m44s). Windows Release build **0 warnings / 0 errors**, actual `FileVersion=1.13.4.0`.
- Ngưởi dùng chọn tạo `v1.13.4` **prerelease** để lấy signed artifact; `releases/latest` lúc preflight vẫn là `v1.12.4`. Prerelease không thay đổi T055/full-latest gate.
- `v1.13.4` release commit `0eeefbc102587303be566ed105966a55b11691b8`; workflow `47524276619` completed **success** sau signing approval của ngưởi dùng. Release vẫn `isPrerelease=true`: https://github.com/HKStudio011/router-balancing/releases/tag/v1.13.4.
- Downloaded outer ZIP: **547,604,863 bytes**, SHA-256 `ba829261d8453ab9116bf946a59550677d370ac587553b79e6f6ae767a7aea71`; signature SHA-256 `3bebf16ff55d3c8535dd4fb34bcdf99c1277f8abfaa1c823d6ca9979a95eed0e`, khớp `SHA256SUMS.txt`. Outer/nested ECDSA và attestation đều verify thành công.
- Nested ZIP: **257,557,728 bytes**, SHA-256 `f4e0a250238bf1360a44374be012e5a86ee83a370aa656422d8dd773cece71d1`. Outer identity `1.13.4`, nested `1.13.4-legacy`; App `FileVersion=1.13.4.0`, assembly version `1.13.4.0`, product version `1.13.4+0eeefbc...`. Evidence root: `C:\Users\trucn\AppData\Local\Temp\opencode\v1134-release-47524276619`.
- Post-publish check: `releases/latest` vẫn `v1.12.4`. Asset download/trust/version evidence không chứng minh App auto-update, stable launch hoặc rollback; T055/T058 vẫn **BLOCKED**.
- 2026-12-06 clean-runner implementation: driver build reference đúng released `v1.12.4` Core và test so khớp SHA-256 của DLL, không dùng current Core. `DownloadProductionAsset_UsesReleasedNetworkDownloaderAndValidSignature` PASS (37s): download thật outer/signature qua network, đúng length/hash và isolated TEMP.
- `V1134_ProductionDownload_MigratesAndStableLaunches` **PASS (3m19s)** với production-signed `v1.13.4`: released downloader/updater → `Committed=1.13.4-legacy`, authenticated App control-plane healthy, actual App `FileVersion=1.13.4.0`, product version prefix `1.13.4`, stable second launch và Owner count giữ nguyên. Log: `C:\Users\trucn\AppData\Local\Temp\opencode\v1134-production-success.log`.
- CI run `47560431377` **KHÔNG ĐƯỢC TÍNH LÀ PASS**: cả success/rollback đều `succeeded: 0, skipped: 1` vì GitHub runner elevated, không có artifacts. Đã sửa workflow dùng standard Windows user, bắt `succeeded: 1`, `skipped: 0` và `if-no-files-found: error`.
- Clean run `47565247984` **PASS cả hai production paths** với standard user và isolated profiles. Success: `Committed=1.13.4-legacy`, App PID `7324`, 42s, `succeeded: 1`, `skipped: 0`; rollback: `RolledBack`, legacy PID `9096`, 25s, `succeeded: 1`, `skipped: 0`. Cả hai dùng outer length/hash đúng `547604863` / `ba829261…`. Evidence root: `C:\Users\trucn\AppData\Local\Temp\opencode\v1134-ci-acceptance-47565247984`.
- Run `47564258447` trước đó cũng PASS cả hai paths; run `47562904241` fail đúng vì profile runneradmin bị denied và đã được sửa bằng isolated profile. Không còn dùng skip run làm evidence.
- Requirement cùng asset từ shipped `v1.13.1` bị thiếu vì `gh release view v1.13.1` trả `release not found`, local cache cũng không có. Ngưởi dùng quyết định **bỏ requirement này ngày 2026-12-06**; đây là waiver, không phải PASS/evidence thay thế.
- Sau cleanup fixes, clean run `47569926782` PASS cả success (`Committed`, App PID `2424`) và rollback (`RolledBack`, legacy PID `1320`) với cùng outer hash. Evidence root: `C:\Users\trucn\AppData\Local\Temp\opencode\v1134-ci-acceptance-47569926782`.
- Final clean run `47584520207` PASS cả hai: success `Committed`, App PID `7120`, `succeeded: 1`, `skipped: 0`; rollback `RolledBack`, legacy PID `7876`, `succeeded: 1`, `skipped: 0`. Evidence root: `C:\Users\trucn\AppData\Local\Temp\opencode\v1134-ci-acceptance-47584520207`.
- PR CI `47584520234` **PASS** (build Windows + filtered full test suite, 11m19s). T055/T058/T061 hoàn tất theo waiver `v1.13.1`; release `v1.13.4` vẫn prerelease cho tới quyết định merge/promote của ngưởi dùng.
- Rollback production test đã được thêm nhưng không rerun trên máy ngưởi dùng vì production App phải giữ chạy. `.github/workflows/legacy-production-acceptance.yml` chạy success + rollback trên clean `windows-latest` và upload evidence; cần workflow PASS trước khi đề xuất promote.
- Production success path đã có evidence ở trên; production rollback và clean-runner matrix vẫn chưa hoàn tất nên full/latest gate vẫn đóng.

## Released-binary acceptance

Tất cả scenarios dùng install roots và APPDATA/LOCALAPPDATA/state directories tạm, exact PID cleanup và test-only ECDSA key. Không dùng production AppData hoặc real provider quota.

Command template:

```powershell
dotnet "router balancing test/bin/Debug/net10.0/router balancing test.dll" --explicit on --filter-method "<method>"
```

| Scenario | Kết quả | Evidence |
|---|---|---|
| `LegacyV1124_BridgePackage_MigratesAndStableLaunches` | PASS (3m12s, `1.13.0`) | Released `v1.12.4` updater → nested `1.13.0-legacy` Committed, Owner healthy, default App `OwnerControlClientFactory.GetStatus` authenticated thành công trong isolated state, UI detach giữ Owner và second stable launch không tạo Owner mới. |
| `LegacyV1124_NestedSignatureTamper_RollsBackReleasedHashes` | PASS (2m03s) | Outer signature hợp lệ, nested signature tamper bị từ chối; released `v1.12.4` hashes khôi phục, không Owner sót. |
| `LegacyV1124_OwnerFailure_RollsBackReleasedHashes` | PASS (4m20s) | Port bị chiếm làm Owner fail sau candidate creation; rollback hashes đúng. |
| `LegacyV1124_RestoreFailure_ReturnsRecoveryRequired` | PASS (4m38s) | Backup tamper làm restore fail; outcome `RecoveryRequired`, không giả `RolledBack`. |
| `LegacyV1124_BootstrapStartFailure_ManualRecoveryRestores` | PASS (1m06s) | Bootstrapper invalid làm launch fail; `LegacyRecovery.ps1` khôi phục đúng released hashes. |
| `LegacyV1124_PostCommitAppFailure_PreservesOwnerAndRetries` | PASS (2m52s) | Invalid App sau commit → `RecoveryRequired`, Owner vẫn healthy; thay App hợp lệ và stable retry Committed. |
| `GenerationalV1131Updater_BridgePackage_CommitsWithoutRunningBootstrap` | PASS (2m41s, `1.13.0`) | Shipped `v1.13.1` Updater stage outer `1.13.0`; current Owner/updater prepare → handoff `Committed`, root bootstrap không chạy. |
| `LegacyV1124_ManualFallback_Migrates` | PASS (2m03s) | `Invoke-LegacyBridgeMigration.ps1` với explicit bridge asset → nested Committed và Owner healthy. |
| `OwnerStartupFailure_RetiresInitialKeeperAndOwner` | PASS (1m03s, sau Keeper drain fix) | Trước fix tái hiện Owner kẹt sau `KeeperStarted`; sau khi Owner drain Keeper stdout/stderr, invalid-port startup exit và exact Keeper/Owner cleanup đạt. |

### Giới hạn evidence

- Shipped `v1.13.1` có elevation gate cũ dựa trên admin membership nên scenario tách **shipped Updater stage** và **current Owner/updater prepare**. Release `v1.13.1` đã bị thu hồi và local cache không còn, nên không thể rerun generational post-publish bằng shipped asset; production outer signature/manifest được verify riêng, còn handoff behavior dựa trên local released-fixture evidence.
- `RestoreFailure` từng timeout trước khi có lifecycle logging; rerun với logging đạt `RecoveryRequired` đúng yêu cầu. Không tính timeout cũ là pass.
- `PostCommitAppFailure` cần PE-header guard để tránh native Windows launch dialog; regression `StartAsync_InvalidExecutable_FailsBeforeNativeLaunch` cũng pass.
- Hai explicit skips mặc định của suite vẫn là 10-minute grace và packaged updater smoke khi elevated.
- Combined run 10 scenarios trước Keeper drain fix là **7 pass / 3 fail** (`PostCommitAppFailure`, main stable launch và `OwnerStartupFailure`). Sau fix, main stable launch và `OwnerStartupFailure` được rerun riêng và PASS; không gán kết quả này cho toàn bộ matrix mà chưa combined rerun.
- Theo Scope Clarification 2026-12-03, gate cuối ưu tiên đường update thành công; các finding ngoài đường này là accepted residual, không phải evidence đã sửa.
- Production-signed evidence đã có trong section tiếp theo. Test packages tạm và test-only ECDSA key không được dùng thay thế cho các hashes/production outcomes này.

## Production release `v1.13.0`

- PR #68 đã merge vào `master`; merged commit `957c203b438a1bf666364c99a23e202e7a366f9a`. Annotated tag `v1.13.0` được retarget bằng force-with-lease sau khi người dùng approve, release URL: https://github.com/HKStudio011/router-balancing/releases/tag/v1.13.0.
- Release workflow `47267213353` hoàn tất: build dual-format, sign outer/nested, SHA256SUMS, provenance và upload assets. `LEGACY_BRIDGE_PACKAGE_ID=v1.13.0`.
- Outer SHA-256: `2c0848a0d8cfad447ec0f155051b87dbcdb3a9d930429c70e94797a7960d0f1d`; nested SHA-256: `9c6252264c3074e3dd2559e3f72847c8de221de72db27c88f7dc55d56e315093`; package size **547,571,087 bytes**.
- Downloaded outer/signature/nested đều verify bằng production trust root; outer/nested manifest coverage và hashes đạt; provenance của ZIP và `.sig` đều verify. App `FileVersion=1.13.0.0`.
- Production post-publish migration dùng released `v1.12.4` trên temp install/AppData/state: outcome `Committed`, `releaseId=1.13.0-legacy`, `owner-launch.json` tồn tại và Owner health `status=ok`. Evidence root: `C:\Users\trucn\AppData\Local\Temp\rb-v1130-postpublish-223adfc1b55e433d98e142d0f511a6b0`.
- Release bắt đầu ở prerelease để không kích hoạt latest auto-update trong lúc verify; sau khi production legacy acceptance đạt đã chuyển thành **full/latest release**.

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
- Release-candidate full .NET suite trên `master` sau merge/version/nullable guard: **1810 passed / 0 failed / 12 explicit skips** (2m56s). Gồm 10 released-binary acceptance tests được skip mặc định và chạy riêng theo evidence ở trên, một 10-minute grace test và một packaged smoke test.
- Focused `1.13.0` identity/package suites: **44 passed / 0 failed**. Một trace regression (`KeyNotFoundException` che PE validation) được full suite bắt và sửa bằng `TryGetValue`; focused regression và full rerun đều GREEN.
- Windows MAUI Release build trên `master`: **0 warnings / 0 errors**; `FileVersion=1.13.0.0` sau version bump và nullable guard.
- Go test/vet: `go test ./...` và `go vet ./...` pass tại `sidecar/opencode-proxy` (cached rerun sau lỗi unlinkat test binary tạm thởi).
- Integration commits: merge `43c4ded`, version `fc36a68`, nullable guard `4533ae7`; release candidate không có uncommitted source changes.
- Independent final review: **đã chạy** tại `358283e`; verdict `No` trước Scope Clarification. Success-path blocker được sửa và các residual còn lại được người dùng chấp nhận theo danh sách dưới đây.
- Spec Kit convergence: **converged theo Scope Clarification 2026-12-03**; 18 FR, 6 SC, 8 acceptance scenarios, 8 edge cases và 12 plan decisions đã đối chiếu; không có actionable gap mới trong scoped gate.
- Phase 7 convergence: `FR-005`, `FR-015`, `SC-001`, plan Phase 5 và T037–T041 đạt; scoped implementation đã hội tụ. Production legacy post-publish acceptance và remote-tag handling đã hoàn tất theo section Production release.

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
- Migration health có bounded deadline 2 phút cho cold-start/SQLite diagnostics; fixture cleanup chờ exact tracked PID tối đa 30 giây trước khi xóa temp, tránh xóa runtime DLL khi process chưa thoát.

## Accepted residuals theo quyết định phạm vi 2026-12-03

Independent review ở `358283e` trả **Ready to merge: No** trước khi người dùng thu hẹp release gate về đường chuyển tiếp một lần chạy/update thành công. Các mục sau được chấp nhận là residual, **không tuyên bố đã sửa**:

- TOCTOU giữa restore-pending check và zero-timeout lock acquisition.
- Long-lived Owner có thể giữ stdout/stderr pipes sau updater exit và ảnh hưởng một số handoff failure paths sau bridge.
- Lỗi journal write cuối có thể đi nhầm vào rollback sau committed launch record.
- Post-commit launch logging có thể làm mất release/generation metadata trong recovery outcome khi chính log path lỗi.
- `PostCommitAppFailure` trong combined run trước Keeper fix timeout ở stable retry; chưa có combined rerun sau fix và không được tính là PASS mới.

## `v1.13.2` launch-settings hotfix evidence

- Production DB log lúc `2026-12-04T06:48Z` xác nhận `Cannot start process because a file name has not been provided` trong `OwnerControlClientFactory.StartOwner`, làm `SocketOwnerProxyHost` không đạt `IsRunning` và UI treo loading.
- Deserialize production `owner-launch.json` bằng default options trả `OwnerExecutablePath=null`, `GenerationDirectory=null`, `PackagePath=null`, `Port=0` dù JSON có đủ camelCase fields. Cùng file với `PropertyNameCaseInsensitive=true` trả đúng paths và `Port=5280`.
- Unit `OwnerControlClientFactoryTests`: **2/2 PASS** — camelCase phải truyền executable path tới process start; invalid record phải throw `InvalidDataException` trước start. Trước fix cả hai RED đúng `Cannot start process because a file name has not been provided`.
- Process `OwnerRestartSmokeTests`: trước fix RED đúng lỗi filename rỗng. Sau parser + propagation, scenario stop Owner và restart bằng camelCase record **PASS (39s)** với authenticated `GetStatus`, `releaseId=restart-a`, `DispatchAllowed=true`. Evidence root: `C:\Users\trucn\AppData\Local\Temp\rb-released-b456ade92a5642ca97ac46161bfb936f`.
- `StartOwner` truyền `ROUTER_BALANCING_RELEASE_PUBLIC_KEY` cho debug trust và `ROUTER_BALANCING_DATA_DIRECTORY` từ parent của `RoleDirectory`; production Release vẫn dùng pinned production trust root.
- `v1.13.0` đã chuyển prerelease để chặn latest update; `releases/latest` sau khóa trở lại `v1.12.4`. `v1.13.2` là replacement bridge, không thay immutable `v1.13.0` asset.
- Focused `1.13.2` identity/package/parser suites: **47 passed / 0 failed**. Full .NET suite sau hotfix và absolute-path validation: **1813 passed / 0 failed / 13 explicit skips** (3m06s).
- Windows Release build sau hotfix: **0 warnings / 0 errors**, App `FileVersion=1.13.2.0`.
- Production cold-start evidence: lúc timeout 30s, roles chỉ xuất hiện sau khoảng 32s nên factory báo `Socket Owner did not publish a fresh role record`. Sau khi tăng role/verify timeout lên 120s, cùng production Owner `1.13.2` restart thành công với `ReleaseId=1.13.2;DispatchAllowed=True`. Evidence root: `C:\Users\trucn\AppData\Local\Temp\rb-v1132-restart-a5529bad9dd74b11b8e8eb0f3a81079f`.
- Signed asset dùng lại cho cold-start check: outer SHA-256 `340291376ec47b337b202c5423ef1eef3f8fa790835780f415e6c91cf1ff44ef`, nested SHA-256 `8c45df63f03c9b23a0791767806f88c8f3216c9dd117362a8bbeee766cacaacd`, package size 547,575,253 bytes; attestation verified. Không tạo release mới cho timeout fix.
- Hotfix convergence: T043–T047 hoàn tất. OCR Delegate re-review không có finding mới; deserializer, absolute-path validation, state propagation và bounded 120s cold-start đều có evidence. `releases/latest` vẫn là `v1.12.4`, không có release mới sau timeout fix.
- `v1.13.3` release candidate: focused identity/parser suites **47/47 PASS**; full .NET suite **1813 passed / 0 failed / 13 explicit skips**; Windows Release build **0 warnings / 0 errors** với `Version=1.13.3.0`, `ApplicationDisplayVersion=1.13.3` và actual `FileVersion=1.13.3.0`.
- Production `v1.13.3`: PR #73 merged tại `1572a63b6649bf3d4724320c540384f48c167823`; workflow `47368294835` build/sign/upload thành công. Outer SHA-256 `e404ebf16eae39e055c458b573c8b717d2d7f23983bdf52496917d72f4e5215e`, nested SHA-256 `4b2b9bea72c055c706a2aab61d4c74c926920d1574f77937bcd80ac3176a19a0`, package size **547,575,437 bytes**.
- Post-publish downloaded production restart: App `FileVersion=1.13.3.0`, `ReleaseId=1.13.3;DispatchAllowed=True`, outer/nested signatures, manifest coverage/hashes và attestation đều verified. Evidence root: `C:\Users\trucn\AppData\Local\Temp\rb-v1132-restart-1d717da9674d413d8e0621237bc2b46c`. Release đã chuyển từ prerelease sang **full/latest** tại https://github.com/HKStudio011/router-balancing/releases/tag/v1.13.3.
