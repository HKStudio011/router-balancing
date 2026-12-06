# Contract: Legacy migration CLI và process outcomes

## 1. Generation updater hiện có

`RouterBalancing.Updater --generation` giữ nguyên arguments và semantics. Với outer package, `releaseId=<release>`; với nested package, `releaseId=<release>-legacy`.

Signature/manifest/hash failures trả exit khác 0 và không tạo committed generation.

## 2. Legacy migration updater

```text
RouterBalancing.Updater --migrate-legacy
  --legacy-dir <install-root>
  --generation-dir <install-root/Generations/release-id>
  --package <signed-nested-zip>
  --signature <nested-signature>
  --public-key <pinned-public-key>
  --release-id <release-id>
  --port <port>
  --owner-exe <generation/Owner/RouterBalancing.SocketOwner.exe>
  [--state-directory <isolated-state>]
  [--defer-legacy-restore]
```

### `--defer-legacy-restore`

- Chỉ thay đổi callback rollback sau khi `MigrateAsync` ném lỗi.
- Vẫn kill exact Owner/candidate process đã tạo và xóa uncommitted launch/current-generation records.
- Không start root `router-balancing.exe`; bootstrapper chịu trách nhiệm restore sau khi nó thoát.
- Không được bỏ journal, exception, exit code lỗi hoặc Owner health checks.
- Không có flag này, behavior cũ giữ nguyên để `GenerationalUpdateLauncher` không đổi.

## 3. Bootstrapper modes

### StableLaunch

Điều kiện: state directory có `owner-launch.json` hợp lệ và recorded App nằm trong install root/Generations.

Hành vi: start recorded App bằng exact path, ghi outcome/PID rồi exit 0. Không đọc nested package, không stage, không kill/restart Owner.

Record invalid hoặc nằm ngoài install root: `RecoveryRequired`, không tự migrate.

### Migrate

Điều kiện: không có committed launch record và migration metadata/package được cung cấp.

Thứ tự bắt buộc:

1. Validate metadata và relative paths.
2. Run `--generation` cho nested package.
3. Run `--migrate-legacy --defer-legacy-restore`.
4. Nếu updater exit 0, commit đã đạt; start new App và ghi `Committed`.
5. Nếu lỗi trước commit, start restore watcher và trả nonzero; chỉ ghi `RolledBack` sau khi hashes thật được khôi phục.
6. Nếu lỗi sau commit, giữ Owner/generation và trả `RecoveryRequired`.

## 4. Outcome contract

File `legacy-bootstrap-result.json` trong state directory:

```json
{
  "state": "Committed | RolledBack | RecoveryRequired",
  "releaseId": "<release>-legacy",
  "generationDirectory": "<absolute-generation-path-or-null>",
  "appProcessId": 0,
  "legacyProcessId": null,
  "error": null,
  "processExitCode": 0
}
```

PID `0` trong ví dụ chỉ là schema placeholder; outcome thật phải dùng PID dương hoặc `null`. File không chứa public role capabilities, API keys, request data hay signing private key. Nếu outcome không ghi được, fallback error log vẫn phải giữ `RecoveryRequired` semantics và bootstrapper exit nonzero.

## 5. Manual recovery

`LegacyRecovery.cmd` gọi `LegacyRecovery.ps1` với install root là thư mục chứa script.

- Không nhận remote paths từ metadata.
- Khôi phục mọi allowed root collision từ `LegacyBackup/v1.12.4`.
- Verify hashes sau copy trước khi start legacy App.
- Quarantine `owner-launch.json`, `current-generation.json`, `runtime/owner-epoch`, `runtime/ui-owner.json`, `runtime/updater-owner.json` dưới `legacy-rollback-state`; không xóa DB/settings.
- `-NoLaunch` chỉ ghi `FilesRestored`, không được coi là evidence App usable. Outcome này chỉ thuộc `legacy-recovery-result.json`, không mở rộng bootstrap outcome schema ở trên.
- Khi có launch, truyền đúng `ROUTER_BALANCING_DATA_DIRECTORY` và chỉ ghi `RolledBack` sau khi `/health` trên listener thuộc đúng legacy PID trả HTTP 200 trước 60 giây.
- Nếu hash/readiness sai, in lỗi, cleanup đúng process instance và outcome là `RecoveryRequired`.

## 6. Process và state isolation

- `ROUTER_BALANCING_DATA_DIRECTORY` override state directory cho acceptance; mặc định `%AppData%/router-balancing`.
- Tests cũng đặt APPDATA/LOCALAPPDATA tạm cho mọi child processes.
- Cleanup chỉ exact PIDs được outcome/process handles ghi nhận.
