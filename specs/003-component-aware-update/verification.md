# Verification: Component-Aware Update v1.13.5

## Release-candidate automated evidence — 2026-12-17

- Release identity: `v1.13.5` / `1.13.5`; App `FileVersion=1.13.5.0`. Version đã có sẵn nên không bump thêm.
- Release workflow regression: `ReleaseWorkflow_PackagesComponentLayoutAfterBinarySigning` RED vì workflow còn gọi `publish-generation.ps1`, GREEN sau khi chuyển sang `publish-component-package.ps1`, publish/sign root bootstrapper và kiểm root/component manifests.
- Dependency regression: `ReleasePackage_PinsPatchedValidationDependency` RED trước khi pin, GREEN với `Microsoft.Extensions.Validation 10.0.16`. `dotnet list router-balancing/router-balancing.csproj package --vulnerable --include-transitive` sau fix: **no vulnerable packages**. Advisory: CVE-2026-136568/GHSA-rqwp-67g9-2w53.
- Focused release/package suites: **7/7 PASS**.
- Full serial .NET suite: **2196 total / 2154 passed / 0 failed / 42 skipped** trong 10m01s. Các explicit acceptance skips vẫn được tính là thiếu evidence, không phải PASS.
- Bốn Windows self-contained Release publishes (App, Keeper, Owner, root bootstrapper): **PASS, 0 warnings/errors** ở RC2 sau security patch.
- Local RC2 component package: **293,063,330 bytes**, SHA-256 `b95211f9c77fc4b2202a608a567cd61989579b1014f433d168e11a29e13ad736`; 1,574 bundle files, đủ App/Owner/Keeper, root `router-balancing.exe`, `component-manifest.json`; toàn bộ file sets/hashes đã recompute và khớp. Đây là artifact local chưa ký production; số liệu GitHub asset được ghi riêng sau workflow.

## Release ruling — 2026-12-17

Ngưởi dùng xác nhận không còn đi theo hướng đóng gói `LegacyMigration/package.zip`, `.sig` hoặc `LegacyBackup/v1.12.4`. Release chỉ dùng component package với root entry point; previous release được tải on-demand khi recovery cần. Các guard implementation tests lịch sử không được dùng để claim package mới chứa guard hoặc previous binaries.

GitHub Release bắt đầu ở **prerelease** để ngưởi dùng test thủ công. Không promote latest tự động và không thay đổi latest `v1.12.4` trong bước này.

## T041 focused security-scope assessment

- Previous release identity bị giới hạn `vX.Y.Z`; package và signature được tải từ release tương ứng và verify ECDSA production trust root trước extraction/restore.
- ZIP paths đi qua `SafePayloadPath`, chặn traversal/reparse/symlink; restore giới hạn component/failed-manifest paths và giữ evidence khi `RecoveryRequired`.
- Process stop dùng PID + start-time + executable path; App-only không kill process tree.
- Diagnostics dùng shared redaction cho credentials/capability/private keys/prompt-response.
- Full `security-audit` workflow không được kích hoạt vì không có explicit pentest/full-audit request. Release build phát hiện và vá NU1903 high severity bằng `Microsoft.Extensions.Validation 10.0.16`; scan sau fix sạch.

## Manual acceptance still pending

Các mục sau chờ kết quả test thủ công của ngưởi dùng và **không được đánh dấu PASS**:

- T008/T017/T020: fresh interactive UI, corrupted runtime, Start with Windows và Windows logon + fake request.
- T029: standard-user packaged A→B→C self-update và forced included-updater crash recovery.
- T032: real released `v1.12.4` rollback request/settings/dataset.
- T038: full fresh/App-only/Keeper-only/Owner-only/combined/migration/forced-failure matrix, `failed: 0`, `skipped: 0` và đủ artifacts.

## Production-path remediation evidence — 2026-12-18

- Manifest artifact từ `publish-component-package.ps1` deserialize được bằng production options; `ComponentKind` dùng string-enum converter tương thích cả numeric forms.
- Stable current-payload routing dùng đúng install root và `IAppSettingsService` cho port/LAN; launch record giữ cả hai giá trị. Included updater dispatch qua component executors và Keeper-specific Owner RPC thay vì generation-only path.
- Packaged **A→B→C self-update PASS**: included updater của B/C thực hiện update, combined backend + App readiness thành công, trust root được forward tới Owner mới và transient App move lock được retry có giới hạn.
- Forced crash acceptance **5/5 PASS**: App updater crash, Owner/Keeper backend crash và previous runtime/owned health. Offline giữ đúng hai prepared evidence directories; rollback cleanup xóa evidence sau terminal success.
- Supervisor dùng event-buffered output + one overall exit deadline, không EOF/infinite polling hang. Exact PID+start-time+path cleanup preflight tất cả matches; staging package chỉ bị xóa khi không còn process đang chạy.
- Simulated update từ released `v1.12.4` với component package: **PASS**, migration `Committed` và fake-provider round trip HTTP 200/marker đúng. Previous ZIP được verify và chỉ dùng để quarantine file thuộc payload cũ; unrelated files được giữ và restore khi startup fail. Stable committed record không có `files` vẫn tương thích và không kích hoạt download. `operator-backup/config.json` được xem là persistent data hẹp, không gây validation failure hay previous download lặp lại và vẫn tồn tại sau `Committed`.
- Independent final re-review của manifest, fresh-stable port/LAN, supervisor deadline và Keeper staging: **Ready: Yes**, không còn Critical/Important/Minor.
- Final full serial suite: **2218 total / 2176 passed / 0 failed / 42 skipped** trong 11m08s. Các explicit acceptance skips vẫn không được tính là PASS.
- WebView2 cache cũ được quarantine trước validation và chỉ xóa sau readiness; `payload-root.txt` đảm bảo nested-generation resume đúng root và không ghi đè cache không liên quan. Persistent runtime chỉ gồm exact `router-balancing.exe.WebView2/` (legacy root) và `App/router-balancing.exe.WebView2/`; mọi unlisted file khác vẫn bị reject và signed files vẫn phải khớp SHA-256.
- Simulated update với cả stale legacy-root/App cache + fake request **PASS**; stable bundle không chứa WebView path. Metadata-write failure có regression retry, quarantine tạo/metadata nằm trong rollback guard và lỗi trước move không để lại retry blocker. Independent re-review cuối: **Ready: Yes**, không còn findings; focused security review không phát hiện signed-manifest/path bypass.
- RC5 từ release source cuối: bốn Windows self-contained publishes **0 warnings/errors**. Local unsigned component ZIP **293,082,022 bytes**, SHA-256 `941c4d97b5fc8cd552673eb37255eb977e65fb9d9289443e2b7319ac97f24d4e`; 1,574 files với exact file-set/hash verification, `FileVersion=1.13.5.0`, đủ root entry point/component manifests. GitHub-signed asset sẽ được verify riêng sau workflow.

## GitHub CI/release evidence

- Acceptance run `50357855023`: request-response và simulated-update-request PASS; Dataset update/restart **PASS** với 4 request IDs/4 records đúng một lần, `requestsWithAppUiClosed=true`, `inFlightUpdateWindowObserved=true`, `migrationPort=65386`, `configuredPublicPort=8417`. Dataset oracle stop đúng App identity (không kill Owner/Keeper) và đọc configured port sau migration.
- Fresh interactive UI không chạy trên hosted runner vì `InstallRdpSessionHost` yêu cầu restart. Scenario này được rút khỏi hosted PR gate và vẫn là manual acceptance, không phải PASS; script interactive chỉ dành cho Windows VM phù hợp. T008/T017/T020/T032/T038 vẫn mở.
- PR #79 merge commit `127fb1739a83867b012b1d71c757f51b8797ada9`: hosted acceptance **PASS** và master CI `50373513707` **PASS**. Merged-result local suite: **2218 total / 2176 passed / 0 failed / 42 skipped** trong 12m26s. Unrelated CI-only flaky failures trước đó không xuất hiện ở rerun/master CI.
- Annotated tag `v1.13.5` dereference tới merge commit trên; GitHub Release URL **https://github.com/HKStudio011/router-balancing/releases/tag/v1.13.5**, `isPrerelease=true`, **không promote latest**.
- Release workflow attempt 2 đúng **Build component package**; attempt 1 sai do repo variable `LEGACY_BRIDGE_PACKAGE_ID=v1.13.5` nên bị từ chối và không được chấp nhận. Variable đã đặt `v1.13.1` cho bridge cũ; attempt 2 có `Download released v1.12.4 backup` và `Build legacy bridge package` skip.
- GitHub asset `router-balancing-v1.13.5-win.zip`: **311,947,874 bytes**, SHA-256 `b06f38a3456e0ab07f00c3841d1f2282a6b480e9d189d8da11d8a2aab14c66c5`; `.sig` và `SHA256SUMS.txt` đã upload. ECDSA release signature, asset digests và `gh attestation verify` cho cả ZIP/`.sig` với workflow/release ref/merge digest **PASS**.
- Extracted component payload có 1,592 bundle files và 1,588 component files; **3,180 manifest entries** khớp SHA-256. Không có `LegacyMigration/`, `LegacyBackup/` hoặc WebView runtime entries trong payload. App `FileVersion=1.13.5.0`; root bootstrapper vẫn `1.0.0.0` riêng và không dùng làm App identity.

## v1.13.6 manual hotfix — 2026-12-20

- Manual test từ released `v1.12.4` trên `DESKTOP-81BG` ghi `RecoveryRequired` với `Source and destination path must have identical roots`; install nằm trên `D:` còn AppData trên `C:`. Nguyên nhân là quarantine flat/WebView2 được đặt trong state directory khác volume với payload.
- Flat/WebView2 quarantine giờ nằm cùng volume với payload root; flat quarantine ghi source root được giới hạn trong install root và kiểm tra reparse ancestor bằng `SafePayloadPath`. v1.13.6 còn tương thích restore WebView2 quarantine cũ từ AppData.
- Update modal toàn màn hình chỉ chặn khi update đang chạy; terminal/recent progress thành card không chặn, đóng được. Root console bootstrapper vẫn tự đóng sau App readiness — đây là launcher, không phải App crash.
- Focused recovery/modal suites sau các fix: **117 total / 115 passed / 0 failed / 2 explicit skips**; junction-marker regression RED trước fix và PASS sau fix. App v1.13.6 build PASS, `FileVersion=1.13.6.0`.
- Full serial suite cuối sau junction fix: **2225 total / 2183 passed / 0 failed / 42 skipped** trong 11m02s.
- PR #81 merge commit `6fbc5bae7ef4fb1ea789fa11d2a4d6e1a0939fec`; CI build-and-test và hosted acceptance đều **PASS**. Annotated tag `v1.13.6` dereference tới merge commit; GitHub Release **https://github.com/HKStudio011/router-balancing/releases/tag/v1.13.6** là prerelease, không promote latest.
- Release workflow `50578685195` đúng **Build component package** và skip legacy bridge. GitHub ZIP **311,952,856 bytes**, SHA-256 `deadc7055909fe0125d5cfa8b0661ebd4ac96009efd06407b1d7a5cde6fc89b4`; ECDSA `.sig`, `SHA256SUMS.txt`, asset digests, attestation và 3,180 manifest entries đã verify **PASS**. App `FileVersion=1.13.6.0`; payload không chứa LegacyMigration/LegacyBackup/WebView runtime.
- Isolated E2E trên `DESKTOP-81BG` với install root `D:\Temp\rb-v1136-e2e\install`, state `%TEMP%\rb-v1136-e2e-state` và migration port `15281`: payload `v1.12.4` + released `v1.13.6` ZIP/`.sig` đã verify signature/hash; updater chạy trong interactive session 4, exit **0**; `legacy-bootstrap-result.json` là **Committed**, releaseId `1.13.6`, appProcessId `15824`.
- Sau E2E, App/Owner/Keeper đều còn sống trong session 4 và `Responding=True`; root bootstrapper đã tự đóng sau Dashboard readiness. Temporary scheduled task đã được xóa; production install/state không bị thay đổi và `latest` vẫn là `v1.12.4`.
- Launch đầu tiên qua XPipe shell chạy ở session 0 crash `0xC000027B` trong `Microsoft.UI.Xaml.dll`; đây không phải acceptance cho GUI vì session 0 không có interactive desktop. Package giống hệt chạy trong session 4 thì PASS, nên crash này không phải lỗi double-click/update của release.
- Lần E2E sạch đầu tiên fail vì App isolated của test trước vẫn chạy và giữ global `SingleInstanceGuard` mutex; sau khi dừng đúng ba process isolated cũ và xóa chỉ E2E root/state, clean run PASS. Đây là lỗi harness, không phải defect của v1.13.6. Evidence này không tự đóng T008/T017/T020/T032/T038.

### Production clean update — 2026-12-20

- Production `DESKTOP-81BG` trước đó là failed `v1.13.5` trên nền `v1.12.4` với `RecoveryRequired` cross-volume. Được backup tại `D:\Temp\rb-production-backup-20261220-182507` (state 6 files; failed install 2,664 files), rồi khôi phục `v1.12.4` sạch từ ZIP trong Downloads đã verify signature/SHA-256 `0afbcfaa0f705780d0a5626032e243f16789c50616a98dbe8762e2db85bd518c`.
- Clean production update `v1.12.4 → v1.13.6` dùng released ZIP đã verify, chạy updater trong interactive session 4 với production AppData mặc định: updater exit **0**; `legacy-bootstrap-result.json` là **Committed**, releaseId `1.13.6`, appProcessId `20740`. Attempt scheduled đầu fail trước khi updater start do wrapper; sau khi bắt lỗi và dùng lại `Start-Process` đã PASS trong isolated E2E, rerun PASS.
- Sau update, production App/Owner/Keeper đều đang chạy trong session 4 và `Responding=True`; bundle releaseId `1.13.6`, App `FileVersion=1.13.6.0`; DB và queue snapshot cũ vẫn nằm trong state. Temporary scheduled task đã xóa.
- Đây là production elevated interactive update, không phải standard-user matrix T038 và không tự đóng T008/T017/T020/T032/T038.

### Promotion to latest — 2026-12-20

- Sau isolated và production clean update PASS, người dùng xác nhận promote `v1.13.6` từ prerelease thành release. GitHub Release `v1.13.6` chuyển `isPrerelease=false`; `releases/latest` là `v1.13.6`, target commit `6fbc5bae7ef4fb1ea789fa11d2a4d6e1a0939fec`.
- Quyết định này chấp nhận residual risk từ các manual gates còn mở: T008/T017/T020, T029, T032 và T038. Các mục này vẫn chưa được đánh dấu PASS.

## Spec Kit convergence và manual-test outcome

Pending T042 và kết quả manual acceptance ở trên.
