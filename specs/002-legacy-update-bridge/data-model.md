# Data Model: Legacy Update Bridge

## BridgePackageIdentity

| Field | Validation |
|---|---|
| `OuterReleaseId` | `<release>`; ký tự theo `ValidateReleaseId`; dùng cho update từ `v1.13.1`. |
| `MigrationReleaseId` | `<release>-legacy`; khác OuterReleaseId; dùng cho nested migration. |
| `PackageId` | Có tiền tố `v`; chỉ dùng đặt tên asset `router-balancing-<package-id>-win.zip`. |
| `OuterManifestHash` | SHA-256 của outer `bundle.json`. |
| `MigrationManifestHash` | SHA-256 của nested `bundle.json`; không được đổi khi OuterManifestHash đổi. |

**Invariant:** Hai release identities không được trỏ tới cùng một manifest hoặc hai immutable directories khác nhau với cùng ID.

## LegacyMigrationMetadata

Lưu trong outer package tại `LegacyMigration/metadata.json`.

| Field | Validation |
|---|---|
| `releaseId` | Bắt buộc bằng MigrationReleaseId. |
| `packagePath` | Bắt buộc `LegacyMigration/package.zip`. |
| `signaturePath` | Bắt buộc `LegacyMigration/package.zip.sig`. |
| `legacyBackupPath` | Bắt buộc `LegacyBackup/v1.12.4`. |

Public key không nằm trong metadata; bootstrapper dùng pinned `GenerationTrustedReleaseKey.PublicKeyBase64`.

## LegacyBackupManifest

| Field | Validation |
|---|---|
| `sourceVersion` | Bắt buộc `1.12.4.0`. |
| `files` | Tên tương đối, SHA-256 và kích thước của từng released entrypoint/runtime file. |
| `allowedRootCollisions` | Tập filenames bootstrapper được phép ghi đè; mọi collision khác fail packaging. |

Tối thiểu backup gồm `router-balancing.exe`, `router-balancing.deps.json`, `router-balancing.runtimeconfig.json`, `hostfxr.dll` và mọi collision thực tế được phát hiện.

## MigrationOutcome

Lưu tại state directory cô lập, không chứa secret.

| Field | Validation |
|---|---|
| `state` | `Committed`, `RolledBack`, `RecoveryRequired`. |
| `releaseId` | MigrationReleaseId khi đã stage; có thể null nếu fail trước khi đọc metadata. |
| `generationDirectory` | Phải nằm trong install root/Generations khi có giá trị. |
| `appProcessId` | PID App mới khi start thành công; nullable. |
| `legacyProcessId` | PID app cũ khi restore start thành công; nullable. |
| `error` | Thông điệp chẩn đoán đã redact; nullable khi Committed. |
| `processExitCode` | Exit code updater/bootstrapper liên quan; không dùng một mình để suy ra commit. |

## State transitions

```text
StableLaunch (nếu committed launch record hợp lệ)
  └─> Start recorded App ─> Committed outcome/no migration

Migrate
  └─> Staging
      ├─ invalid package/identity ─> RolledBack hoặc RecoveryRequired nếu restore fail
      └─> MigratingOwner
          ├─ pre-commit failure ─> RestoringLegacy ─> RolledBack
          │                         └─ restore failure ─> RecoveryRequired
          └─ Owner healthy + launch metadata persisted ─> Committed
                                                        └─ App/outcome failure ─> RecoveryRequired
```

## Invariants

- `Committed` chỉ được ghi sau Owner/Keeper healthy và launch metadata đã persist.
- `RolledBack` yêu cầu released legacy hashes đã khôi phục và không còn candidate process.
- `RecoveryRequired` không được trình bày như `RolledBack` hoặc `Committed`.
- Stable launch không thay đổi package, generation hoặc Owner state.
- Outcome/PID chỉ phục vụ diagnostics/acceptance, không phải authorization evidence.
