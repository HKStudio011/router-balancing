# Implementation Plan: Legacy Update Bridge

**Branch**: `feat/legacy-generational-migration` | **Date**: 2026-12-02 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification từ `specs/002-legacy-update-bridge/spec.md`; approved design từ `docs/superpowers/specs/2026-12-02-legacy-generational-migration-design.md`.

## Summary

Tạo một bridge release duy nhất có outer package tương thích released `v1.12.4` và `v1.13.1`. Outer chứa single-file bootstrapper, LegacyBackup, nested signed generation package và normal App/Keeper/Owner payload. Bootstrapper thực hiện migration trước commit/rollback/stable launch; người dùng `v1.13.1` dùng outer generation identity bình thường. Release sau bridge quay lại generation-only với manual bridge fallback.

## Technical Context

**Language/Version**: C# / .NET 10; PowerShell 7 cho packaging/recovery.

**Primary Dependencies**: Existing RouterBalancing.Updater, Contracts, Socket Owner/Keeper, `System.IO.Compression`, ECDSA release signing, xUnit v3.

**Storage**: Immutable generation files, signed manifests/packages, migration journal/outcome và owner-launch records dưới install/state directories.

**Testing**: xUnit v3 direct runner, PowerShell package smoke, released-binary process acceptance, Windows MAUI build, Go test/vet.

**Target Platform**: Windows x64 desktop; source chỉ released `v1.12.4`, existing generational source `v1.13.1`.

**Project Type**: .NET MAUI desktop + console migration bootstrapper + release tooling.

**Performance Goals**: Không thay đổi request/handoff hot paths; migration hoàn tất theo timeout health hiện có. Download lớn phải có progress/cancel semantics hiện có.

**Constraints**: Dual signed payloads; distinct immutable identities; single-file root không ghi đè legacy managed assemblies; exact PID cleanup; không production AppData/provider quota; chỉ một bridge release.

**Scale/Scope**: Một console project mới, updater flag, packaging scripts/workflow, released-binary acceptance matrix. Bridge ZIP dự kiến lớn hơn 500 MB do nested payload; kích thước thật phải đo và ghi release notes.

## Constitution Check

`.specify/memory/constitution.md` hiện là template, không định nghĩa project-specific gate. Không có constitution violation cần miễn trừ. Áp dụng các gate bắt buộc từ AGENTS/spec: TDD RED trước production change, nullable/implicit usings, không secret logs, full build/tests và independent review.

**Post-design re-check:** PASS. New console project là runtime necessity, không phải organizational-only project; public CLI thay đổi được versioned bằng optional flag giữ backward compatibility.

## Project Structure

### Documentation (this feature)

```text
specs/002-legacy-update-bridge/
├── plan.md
├── research.md
├── data-model.md
├── contracts/
│   └── legacy-migration-cli.md
├── quickstart.md
├── checklists/
│   └── requirements.md
└── tasks.md             # /speckit.tasks output
```

### Source Code (repository root)

```text
src/
├── RouterBalancing.LegacyMigrationBootstrap/
│   ├── RouterBalancing.LegacyMigrationBootstrap.csproj
│   ├── Program.cs
│   ├── LegacyMigrationMetadata.cs
│   ├── LegacyMigrationOrchestrator.cs
│   └── StableLaunchResolver.cs
├── RouterBalancing.Contracts/Generations/
└── RouterBalancing.SocketOwner/

RouterBalancing.Updater/
├── Program.cs                       # optional --defer-legacy-restore
└── LegacyMigrationCoordinator.cs

scripts/
├── publish-generation.ps1          # additional manifest-covered payload
├── publish-legacy-bridge.ps1       # nested + outer composition/signing inputs
├── LegacyRecovery.ps1
└── LegacyRecovery.cmd

router balancing test/
├── Update/LegacyMigrationBootstrapTests.cs
├── Update/LegacyGenerationMigrationTests.cs
├── Update/ReleaseWorkflowTests.cs
└── Update/LegacyReleasedUpdateAcceptanceTests.cs

.github/workflows/
└── release.yml                     # bridge-aware packaging for designated release only
```

**Structure Decision**: Tách bootstrapper thành console project để publish single-file và tránh MAUI/legacy assembly collisions. Reuse updater/generation validators thay vì tạo trust/migration path song song. Logic process/path được tách nhỏ để unit test; released-binary acceptance chứng minh OS process behavior.

## Implementation phases

### Phase 1 — Contracts và TDD scaffolding

- Thêm topology/project config tests cho single-file assembly/runtime contract.
- Viết tests cho metadata validation, outcome state machine, StableLaunch, deferred rollback và collision rules.
- Thêm released fixture resolver đảm bảo test không dùng production AppData.

### Phase 2 — Bootstrapper và updater rollback boundary

- Implement StableLaunch trước, sau đó nested stage/migrate commands.
- Implement pre-commit restore watcher, post-commit `RecoveryRequired`, outcome/PID logging và manual recovery.
- Thêm `--defer-legacy-restore` giữ cleanup nhưng không root relaunch.

### Phase 3 — Dual packaging

- Extend manifest publisher với additional payload directory.
- Build/sign nested package, compose single-file root + released `v1.12.4` backup + nested package + App/Keeper/Owner, rồi tạo/sign outer manifest/package.
- Gate bridge bằng explicit release identity/configuration để release sau quay lại generation-only.

### Phase 4 — Verification và rollout artifacts

- Chạy unit/full suites, packaging smoke và hai released-binary success paths.
- Fault-inject nested tamper, Owner failure, restore failure, post-commit App failure, pre-bootstrap recovery và second launch.
- Ghi `verification.md`, manual fallback guide, package size và independent review trước release decision.

### Phase 5 — `v1.13.0` launch-state remediation

- Chỉ `v1.13.0` là bridge; outer `1.13.0`, nested `1.13.0-legacy`, các release sau generation-only.
- Thêm released-binary regression cho `OwnerControlClientFactory` mặc định dùng isolated state và authenticated `GetStatus`; xác nhận RED trước production change.
- Dùng `StoragePathProvider.GetDataDirectory()` trong App factory/update launcher và resolver tương đương trong launch scripts; truyền state override cho initial migration.
- Giữ committed launch record trước App launch, không tự suy Owner từ payload chưa xác thực.
- Chuyển acceptance/package identities sang `1.13.0`; chạy focused/full/released suites và cập nhật verification/convergence. Không mở auto-update trước production-signed acceptance.

### Phase 6 — `v1.13.3` launch-settings hotfix

- Chuyển `v1.13.0` về prerelease sau production failure; `v1.13.3` là replacement bridge với outer `1.13.3` và nested `1.13.3-legacy`.
- Viết unit regression cho camelCase launch settings và invalid record trước `Process.Start`.
- Dùng một parser case-insensitive, validate required fields cho `OwnerControlClientFactory` và `GenerationalUpdateLauncher`.
- Thêm process smoke: Owner bị stop sau handoff, App factory phải restart Owner từ camelCase record thành công.
- Chạy full suite, production-signed release workflow và post-publish restart acceptance trước khi mở `v1.13.3` full/latest.

### Phase 7 — Production download/recovery incident remediation

- Thu hồi tuyên bố production-ready của `v1.13.3`; không đổi version/publish cho tới khi production download/update/rollback acceptance đạt.
- Viết RED cho download tiến triển vượt tổng timeout cũ, idle stall, premature EOF, Range resume/validator change và cancellation trước khi sửa downloader.
- Viết RED cho quarantine launch/role state, đúng state-directory propagation, restore-only outcome và legacy readiness trước khi sửa automatic/manual recovery.
- Đóng commit boundary: journal failure sau committed launch record không được restore legacy/rollback generation.
- Chạy focused/full suites, OCR Delegate re-review và released-binary network/update/App-start/rollback-App-start acceptance; cập nhật verification bằng evidence thật.

### Phase 8 — `v1.13.4` signed prerelease

- Theo lựa chọn ngưởi dùng 2026-12-05, tạo prerelease `v1.13.4` để lấy production-signed acceptance artifact; giữ latest ở `v1.12.4`.
- Đổi App/package/test identities sang `1.13.4` và `1.13.4-legacy`; verify actual FileVersion và full suite trước publish.
- Publish qua release workflow, verify signatures/hashes/attestation và tiếp tục T055. Không chuyển full/latest khi còn blocker.

### Phase 9 — Clean-runner production acceptance

- Thêm driver test-only build với released `v1.12.4` Core để chứng minh released downloader tải signed `v1.13.4` qua network thật.
- Dùng released updater + production outer asset cho success/stable launch và forced-Owner-failure rollback/legacy health trên `windows-latest`.
- Chạy bằng `workflow_dispatch`, cô lập mọi state và upload logs/outcomes/hashes; không promote latest tự động.
- Viết tests RED cho released-binary resolver/driver contract trước implementation; giữ local production App và provider quota ngoài acceptance.

### Phase 10 — `v1.13.5` stale generation recovery

- RED cho generation cũ mất hoàn toàn: quarantine launch/role state rồi migrate; partial generation/malformed record vẫn `RecoveryRequired`.
- Chỉ migrate sau khi canonical migration metadata hợp lệ, giữ DB/config và không rollback generation đã commit.
- Chuẩn bị `v1.13.5` prerelease với outer `1.13.5`, nested `1.13.5-legacy`; thêm released-install stale-state acceptance bên cạnh success/rollback paths.
- Không promote cho tới khi production-signed clean và stale-state scenarios đều PASS.

## Complexity Tracking

| Violation | Why Needed | Simpler Alternative Rejected Because |
|-----------|------------|-------------------------------------|
| Thêm console project | Root entrypoint phải chạy mà không phụ thuộc MAUI và không overwrite legacy managed assemblies. | MAUI first-run migration và full non-single-file publish đều làm rollback/startup phức tạp hoặc không khả thi. |
| Nested full package làm ZIP lớn | Cùng asset phải qua current `v1.13.1` validator và cung cấp signed package độc lập cho legacy migration. | Reuse outer bị xóa sau legacy update và self-signature không thể nhúng; unsigned/repacked payload vi phạm trust model. |
