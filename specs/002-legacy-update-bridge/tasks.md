# Tasks: Legacy Update Bridge

**Input**: `plan.md`, `spec.md`, `research.md`, `data-model.md`, `contracts/legacy-migration-cli.md`, `quickstart.md`.

**Tests**: TDD bắt buộc; mọi production behavior change phải có RED trước và GREEN sau.

## Phase 1: Setup

- [X] T001 Tạo `src/RouterBalancing.LegacyMigrationBootstrap/RouterBalancing.LegacyMigrationBootstrap.csproj` với `AssemblyName=router-balancing`, single-file `win-x64`, nullable/implicit usings và thêm project vào `router-balancing.slnx`.
- [X] T002 [P] Cập nhật `router balancing test/router balancing test.csproj` và `router balancing test/Contracts/ProjectTopologyTests.cs` để reference/bootstrap project và kiểm tra root publish contract từ `research.md` R2.
- [X] T003 [P] Ghi lại single-file probe configuration/runtimeconfig tối thiểu vào `specs/002-legacy-update-bridge/research.md` nếu implementation làm thay đổi giả định R2.

## Phase 2: Foundational — Shared contracts và package primitives

- [X] T004 [P] Viết failing tests trong `router balancing test/Update/LegacyMigrationMetadataTests.cs` cho metadata parsing, path validation và outcome state validation.
- [X] T005 Implement `LegacyMigrationMetadata.cs`, `BridgePackageIdentity.cs` và `MigrationOutcome.cs` trong `src/RouterBalancing.LegacyMigrationBootstrap/`; áp dụng canonical constraints cho `LegacyMigrationMetadata.releaseId/packagePath/signaturePath/legacyBackupPath`, `BridgePackageIdentity.OuterReleaseId/MigrationReleaseId/PackageId/OuterManifestHash/MigrationManifestHash` và `MigrationOutcome.state/releaseId/generationDirectory/appProcessId/legacyProcessId/error/processExitCode` theo `data-model.md`.
- [X] T006 [P] Viết failing tests trong `router balancing test/Update/StableLaunchResolverTests.cs` cho committed record hợp lệ, offline Owner, record ngoài install root và invalid record không được tự migrate.
- [X] T007 Implement `StableLaunchResolver.cs` trong `src/RouterBalancing.LegacyMigrationBootstrap/` để chain-load recorded App và phân biệt Migrate/StableLaunch/RecoveryRequired theo `contracts/legacy-migration-cli.md`.
- [X] T008 [P] Viết failing tests trong `router balancing test/Update/GenerationPackageTests.cs` cho AdditionalPayloadDirectory, manifest coverage và nested ZIP/signature được hash như payload bình thường.
- [X] T009 Extend `scripts/publish-generation.ps1` với AdditionalPayloadDirectory, giữ atomic immutable rename và reject additional `bundle.json`/path traversal.
- [X] T010 [P] Viết failing tests trong `router balancing test/Update/LegacyBridgePackageTests.cs` cho outer/nested identities, LegacyBackup collision allowlist và manual metadata schema.
- [X] T011 Implement `scripts/publish-legacy-bridge.ps1` để tạo nested package và backup manifest; áp dụng `BridgePackageIdentity` fields cùng `LegacyBackupManifest.sourceVersion/files/allowedRootCollisions` theo `data-model.md`.
- [X] T012 [P] Tạo isolated released-fixture helpers trong `router balancing test/Update/LegacyReleasedFixture.cs` cho released ZIP cache, temp APPDATA/LOCALAPPDATA, exact PID cleanup và cấm production paths.

## Phase 3: User Story 1 — Auto-update từ released v1.12.4 (P1, MVP)

**Independent Test:** Released `v1.12.4` xử lý bridge asset, committed `<release>-legacy`, second launch ổn định và pre-commit failures khôi phục được.

- [X] T013 [P] [US1] Viết failing tests trong `router balancing test/Update/LegacyGenerationMigrationTests.cs` chứng minh `--defer-legacy-restore` giữ Owner/record cleanup nhưng không launch root entrypoint.
- [X] T014 [US1] Implement optional `--defer-legacy-restore` trong `RouterBalancing.Updater/Program.cs` theo `contracts/legacy-migration-cli.md`, giữ behavior cũ khi không có flag.
- [X] T015 [P] [US1] Viết failing success-flow tests trong `router balancing test/Update/LegacyMigrationBootstrapTests.cs` cho nested stage, migrate command, committed outcome và new App launch.
- [X] T016 [US1] Implement `LegacyMigrationOrchestrator.cs` và `Program.cs` của bootstrapper cho Migrate mode; ghi `MigrationOutcome.state/releaseId/generationDirectory/appProcessId/processExitCode` theo `data-model.md` và không chứa secret.
- [X] T017 [P] [US1] Thêm failing pre-commit rollback/restore-failure tests trong `router balancing test/Update/LegacyMigrationBootstrapTests.cs` cho exact PID cleanup, released hashes, `RolledBack` và `RecoveryRequired`.
- [X] T018 [US1] Implement restore watcher trong `src/RouterBalancing.LegacyMigrationBootstrap/LegacyRestoreWatcher.cs`; chỉ ghi `MigrationOutcome.state=RolledBack` sau hash verification và dùng `legacyProcessId/error` theo `data-model.md`.
- [X] T019 [P] [US1] Thêm failing post-commit launch/outcome failure và second-launch tests trong `router balancing test/Update/LegacyMigrationBootstrapTests.cs`.
- [X] T020 [US1] Hoàn thiện post-commit `RecoveryRequired` và StableLaunch retry trong `src/RouterBalancing.LegacyMigrationBootstrap/LegacyMigrationOrchestrator.cs`, không kill Owner hoặc rollback committed generation.
- [X] T021 [P] [US1] Viết failing manual recovery tests trong `router balancing test/Update/LegacyRecoveryTests.cs` cho released hash restore và cấm start khi hash sai.
- [X] T022 [US1] Implement `scripts/LegacyRecovery.ps1` và `scripts/LegacyRecovery.cmd` theo `contracts/legacy-migration-cli.md`, dùng `LegacyBackupManifest.files` theo `data-model.md`.
- [X] T023 [P] [US1] Mở rộng `router balancing test/Update/ReleaseWorkflowTests.cs` để yêu cầu nested signing trước outer manifest, root runtimeconfig/hostfxr và bridge-only gating.
- [X] T024 [US1] Cập nhật `.github/workflows/release.yml` và `scripts/publish-legacy-bridge.ps1` để chỉ bridge release được chỉ định tạo dual-format; release khác giữ generation-only.
- [X] T025 [US1] Tạo `router balancing test/Update/LegacyReleasedUpdateAcceptanceTests.cs` cho released `v1.12.4` success, nested tamper, Owner failure, restore failure, post-commit retry, second launch và pre-bootstrap manual recovery; ghi evidence theo `quickstart.md`.

## Phase 4: User Story 2 — Cùng asset hoạt động từ v1.13.1 (P1)

**Independent Test:** Shipped `v1.13.1` dùng cùng outer asset, đạt `<release>` Committed và không chạy migration bootstrap.

- [X] T026 [P] [US2] Viết failing outer contract tests trong `router balancing test/Update/LegacyBridgePackageTests.cs` cho complete App/Keeper/Owner, outer manifest coverage và migration files inert.
- [X] T027 [US2] Hoàn thiện outer composition trong `scripts/publish-legacy-bridge.ps1` để `v1.13.1` validator chấp nhận asset mà không thay đổi nested identity/signature.
- [X] T028 [US2] Thêm shipped `v1.13.1` acceptance vào `router balancing test/Update/LegacyReleasedUpdateAcceptanceTests.cs`: outer handoff `Committed`, connection continuity và bootstrap không tự chạy.

## Phase 5: User Story 3 — Manual fallback và late adopters (P2)

**Independent Test:** Khi bridge không còn latest, người dùng tìm đúng bridge asset và hoàn tất manual migration/recovery trên temp installation.

- [X] T029 [P] [US3] Viết failing manual fallback contract tests trong `router balancing test/Update/LegacyRecoveryTests.cs` cho explicit bridge asset requirement, signature verification và reject latest generation-only package.
- [X] T030 [US3] Implement `scripts/Invoke-LegacyBridgeMigration.ps1` để chạy released `v1.12.4` updater với bridge asset được chỉ định trên install/state directories được kiểm soát.
- [X] T031 [P] [US3] Viết `docs/update/v1.12.4-manual-migration.md` và `specs/002-legacy-update-bridge/release-notes-template.md` với direct bridge link, package size, planned disconnect, recovery boundary và manual fallback.
- [X] T032 [US3] Chạy manual fallback acceptance bằng `router balancing test/Update/LegacyReleasedUpdateAcceptanceTests.cs` và ghi kết quả vào `specs/002-legacy-update-bridge/verification.md`.

## Phase 6: Polish & Cross-Cutting Verification

- [X] T033 Chạy full .NET suite với `--max-threads 4`, Windows MAUI build/FileVersion và Go test/vet; lưu commands/counts vào `specs/002-legacy-update-bridge/verification.md`.
- [X] T034 [P] Hoàn thiện `specs/002-legacy-update-bridge/verification.md` với outer/nested hashes, package size, released-binary process outcomes và mọi explicit skip/giới hạn.
- [X] T035 Chạy independent final review cho toàn branch; sửa blockers của đường update thành công bằng TDD, rerun affected/full suites và ghi accepted residuals theo Scope Clarification 2026-12-03.
- [X] T036 Chạy Spec Kit convergence giữa `spec.md`, acceptance criteria, implementation và `verification.md`; chỉ đóng feature khi mọi evidence bắt buộc đạt.

## Dependencies & Execution Order

1. T001–T003 setup → T004–T012 foundation.
2. US1 T013–T025 là MVP và phải xanh trước khi gọi bridge là tương thích legacy.
3. US2 T026–T028 tái sử dụng bridge asset nhưng có acceptance riêng cho `v1.13.1`.
4. US3 T029–T032 hoàn thiện policy một bridge release và late-adopter path.
5. T033–T036 chỉ sau khi các story acceptance đạt.

## Parallel Opportunities

- T002/T003; T004/T006/T008/T010/T012 là các test areas độc lập.
- Trong US1, T013, T015, T017, T019, T021, T023 có thể viết RED song song nhưng implement theo dependency và cùng file phải tuần tự.
- T026 và T029 có thể viết song song khi package fixtures ổn định.
- T031 và T034 là tài liệu độc lập sau khi có evidence tương ứng.

## Implementation Strategy

- MVP dừng ở T025 nếu legacy acceptance chưa đạt; không gọi release là tương thích.
- US2 là gate bắt buộc vì cùng asset không được phá `v1.13.1`.
- Không release cho tới khi US3 manual fallback và final verification/review hoàn tất.
- Commit theo từng test→implementation group; không đổi version hoặc publish khi chưa có release decision riêng.

## Phase 7: `v1.13.0` launch-state remediation

- [X] T037 Cập nhật approved design/Spec Kit: chỉ `v1.13.0` là bridge, các bản sau generation-only, bổ sung shared launch-state và authenticated App acceptance theo quyết định người dùng 2026-12-03.
- [X] T038 [US1] Thêm released-binary regression trong `LegacyReleasedUpdateAcceptanceTests.cs` để default `OwnerControlClientFactory` đọc isolated state và gọi authenticated `GetStatus`; chạy scenario và ghi RED trước production change.
- [X] T039 [US1] Dùng `StoragePathProvider.GetDataDirectory()` trong `OwnerControlClientFactory`/`GenerationalUpdateLauncher`, truyền state cho initial migration và cập nhật launch scripts để cùng resolver; rerun T038 tới GREEN.
- [X] T040 Chuyển bridge acceptance/package identities và release/manual docs từ ví dụ `1.13.2` sang `1.13.0`/`1.13.0-legacy`; giữ generational outer identity và release-only gating.
- [X] T041 Chạy focused/full .NET suites cùng released `v1.12.4` main acceptance và generational outer acceptance; cập nhật `verification.md` với App control-plane evidence và các giới hạn còn lại.
- [X] T042 Chạy Spec Kit convergence cho Phase 7; chỉ đóng scoped implementation, không mở auto-update/publish trước production-signed post-publish acceptance và kiểm tra immutable `1.13.0` identity.

## Phase 8: `v1.13.2` launch-settings hotfix

- [X] T043 Tái hiện camelCase launch settings làm `Process.Start` nhận filename rỗng và invalid record bị thiếu validation; viết unit regression RED rồi implement parser case-insensitive/validation tới GREEN.
- [X] T044 Thêm process smoke với camelCase record: stop Owner sau handoff và chứng minh App factory restart Owner bằng released binaries; ghi RED trước khi giữ fix GREEN.
- [X] T045 Đổi bridge fixtures/app version/release identity sang `1.13.2` và `1.13.2-legacy`, cập nhật release notes/verification; giữ `v1.13.0` prerelease và không thay immutable asset.
- [X] T046 Chạy full .NET suite, Windows Release build/FileVersion và production-signed release workflow; post-publish phải stop/restart Owner từ camelCase record trước khi mở `v1.13.2` full/latest.
- [X] T047 Chạy OCR Delegate re-review và Spec Kit convergence cho hotfix; ghi mọi giới hạn còn lại và xác nhận latest endpoint an toàn.
- [X] T048 Phát hành `v1.13.3` với App `Version=1.13.3.0`, `ApplicationDisplayVersion=1.13.3`, bridge identities `1.13.3`/`1.13.3-legacy`; chạy full suite, Windows Release build/FileVersion, production workflow và post-publish restart trước khi mở full/latest. **Kết quả sau đó bị thu hồi bởi incident 2026-12-05; không còn là release acceptance.**

## Phase 9: Production download/recovery incident remediation

- [X] T049 Ghi incident vào Spec Kit, thu hồi production-ready claims và chốt idle/resume/completeness, recovery-state, legacy-readiness và released-binary release gates; không tạo worktree/release.
- [X] T050 [US1] Viết RED rồi sửa download: chứng minh bằng loopback thật rằng tiến triển vượt tổng timeout cũ không bị cắt; thêm idle watchdog, exact byte completeness, cancellation và diagnostics không nhạy cảm.
- [X] T051 [US1] Viết RED rồi thêm bounded retry/backoff và HTTP Range resume; không reuse partial khi server bỏ qua Range/validator đổi, giữ signature verification sau completed download.
- [X] T052 [US3] Viết RED rồi quarantine launch/role state trong automatic/manual recovery, truyền đúng state directory, giữ DB/config và phân biệt `FilesRestored` với `RolledBack` đã verified.
- [X] T053 [US1/US3] Viết RED rồi chỉ ghi `RolledBack` sau legacy readiness; đóng commit boundary để journal failure không rollback generation đã commit.
- [X] T054 Chạy focused/full .NET suites và Windows build; chạy OCR Delegate re-review cho toàn bộ incident diff, sửa Critical/Important bằng TDD. Evidence: full rerun 1824/0/13, Windows build 0/0; host review không có finding mới nhưng không thay production acceptance.
- [X] T055 Chạy released `v1.12.4` production-signed network download → update → App/Owner healthy/stable launch, rồi rollback → App `v1.12.4` usable; kiểm version/FileVersion và cập nhật `verification.md`. Clean run `47569926782` PASS cả hai paths; ngưởi dùng đã waive shipped `v1.13.1` requirement ngày 2026-12-06.

## Phase 10: `v1.13.4` signed prerelease

- [X] T056 Theo quyết định prerelease của ngưởi dùng, đổi App `Version=1.13.4.0`, `ApplicationDisplayVersion=1.13.4`, bridge identities `1.13.4`/`1.13.4-legacy`; full serial suite **1824/0/13**, Windows Release build **0/0**, actual `FileVersion=1.13.4.0`.
- [X] T057 Push release commit `0eeefbc`, tạo `v1.13.4` **prerelease** với `LEGACY_BRIDGE_PACKAGE_ID=v1.13.4`; workflow `47524276619` success, signed outer/nested assets, SHA-256 và attestation verified. `releases/latest` vẫn `v1.12.4`.
- [X] T058 Dùng downloaded prerelease artifact để tiếp tục production network/update/stable/rollback acceptance; clean run `47569926782` PASS success/rollback. `v1.13.1` được ngưởi dùng waive, không được ghi là PASS.

## Phase 11: Clean-runner production acceptance

- [X] T059 Thêm test-only driver/resolver dùng released `v1.12.4` Core để download signed `v1.13.4` qua network; RED trước implementation và không dùng current Core/local package thay thế. Core SHA identity + production signature/hash verified.
- [X] T060 Thêm `workflow_dispatch` acceptance trên `windows-latest` cho success/stable launch và forced-failure rollback/legacy health; isolated state, exact PID cleanup, upload evidence artifacts.
- [X] T061 Chạy workflow, đối chiếu outcomes/FileVersion/logs và cập nhật T055/T058. Final clean run `47584520207`: success `Committed`, rollback `RolledBack`, cả hai `succeeded: 1`, `skipped: 0`; CI `47584520234` PASS. Không tự đổi latest; `v1.13.1` đã được waiver riêng.

## Phase 12: `v1.13.4` real-install incident

- [X] T062 Bổ sung released `InstallUpdateAsync` acceptance trên clean runner, yêu cầu App `1.13.4` mở và healthy. Run `47621775965` PASS cả ba scenarios sau khi sửa driver self-contained và generation oracle.
- [X] T063 Tái hiện production state `1.13.0-legacy` bị mất: resolver cũ trả `RecoveryRequired`; thêm quarantine+migration khi generation mất hoàn toàn, giữ partial generation `RecoveryRequired`. `Another legacy migration is still running` là lock của process khác, không phải file lock cũ tự kẹt.

## Phase 13: `v1.13.5` stale-state recovery release

- [X] T064 Chạy full suite/Windows Release build và OCR Delegate review cho stale recovery; full serial **1829/0/17**, focused **24+5+7**, Release build **0/0**, `FileVersion=1.13.5.0`; host review không có finding mới.
- [X] T065 Tạo `v1.13.5` prerelease với App/FileVersion `1.13.5.0`, outer `1.13.5`, nested `1.13.5-legacy`; workflow `47637313979` success, signatures/hashes/attestation verified, latest vẫn `v1.12.4`.
- [X] T066 Chạy production acceptance success, `InstallUpdateAsync`, rollback và stale `1.13.0-legacy` missing generation trên clean runner `47642907059`; tất cả PASS với `succeeded: 1`, `skipped: 0`.

## Phase 14: Simulated update request acceptance

- [X] T067 Chứng minh request non-stream qua published App/Owner/Keeper `1.13.5` tới fake HTTP provider trên clean runner `47657577707`: HTTP 200/marker đúng, một upstream call, đúng auth/path/model, `succeeded: 1`, `skipped: 0`; không dùng provider quota.
- [X] T068 Trên GitHub Actions run `47671041801`, released `v1.12.4` updater với dual-format `1.13.5` test-signed package đạt `Committed=1.13.5-legacy`; App PID `4492` và một Owner còn sống. Request sau update đạt toàn bộ T067 assertions, mỗi scenario `succeeded: 1`, `skipped: 0`. Không tạo release, latest vẫn `v1.12.4`, chưa kiểm UI readiness.
