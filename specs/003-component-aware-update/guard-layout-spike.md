# Migration guard layout spike — 2026-12-07

## Vấn đề cần giải

Released `v1.12.4` updater chỉ copy payload và start root `router-balancing.exe`; nó không chờ App mới ready và không rollback khi startup fail. Vì vậy hop đầu cần một guard có health-check/recovery, nhưng không được tạo thêm một starter/update framework phức tạp hoặc phá apphost bằng cách đổi tên/self-delete exe đang chạy.

## Layout chọn

```text
install-root/
  router-balancing.exe              # single-file launcher, không load managed App DLL từ root
  router-balancing.runtimeconfig.json
  hostfxr.dll
  App/
    router-balancing.exe            # MAUI App + managed/runtime files cùng thư mục
    ...
  Owner/
  Keeper/
  LegacyMigration/                  # CHỈ tồn tại trong migration package
    migration.json
```

- Launcher start `App/router-balancing.exe` với `WorkingDirectory=App`, nên apphost/deps/runtimeconfig được resolve đúng thư mục App.
- Launcher không phải symlink và không cần copy toàn bộ App DLL lên root.
- `LegacyMigration/migration.json` là opt-in một lần cho hop `v1.12.4`; fresh package không có marker này nên launcher đi normal start ngay.
- Package updater cho các release sau chạy từ staging do supervisor verify, không dùng launcher/migration guard như dependency.

## Success và cleanup

1. Guard start/check App mới và Owner/Keeper theo readiness contract.
2. Sau khi UI/request/Dataset/startup checks đạt, guard xóa `LegacyMigration/`, staging, downloaded candidate và temporary outcomes.
3. Root launcher được phép ở lại **chỉ như generic entry point**, không còn migration metadata hoặc migration loop. Không self-delete/overwrite exe đang chạy.
4. Next start: không có `LegacyMigration/migration.json` nên launcher chỉ start/attach dependency, không chạy migration hay rollback.
5. Nếu giữ lại guard exe là bắt buộc cho normal launch, đây là launcher tối giản, **không phải** permanent updater-first/versioned-installer architecture.

## Failure và rollback

- Trước khi install root bị đổi: start lại App cũ, không tải previous package.
- Sau copy/startup failure: guard tải previous-tag từ GitHub, verify, xóa failed manifest và start `v1.12.4`.
- `RolledBack` sau verified restore + clean runtime + normal start + owned `/health`; fake request/UI acceptance được kiểm riêng, không dùng CDP cho previous stable. Nếu previous download/verify/readiness fail thì `RecoveryRequired`, không giả success.

## Vì sao không chọn các cách khác

- **Self-delete guard sau success:** dễ gây file lock và mất entry point cho lần start sau; không cần thiết nếu migration state được xóa.
- **Symlink root → App:** quyền Windows/Developer Mode và vẫn không giải được fresh launch record/dependency startup.
- **Copy toàn App lên root:** tạo duplicate managed/runtime payload và có thể phá deps/runtimeconfig resolution.
- **Updater-first release:** thêm một bản trung gian không cần thiết; guard đã giải được đúng giới hạn updater released cũ.

## Evidence còn bắt buộc trước khi đánh dấu T010

- Layout smoke trên clean runner: root launcher start được App/Owner/Keeper và apphost không lỗi.
- Success cleanup: next start không chạy migration và không còn `LegacyMigration/`/staging/candidate process.
- Forced failure: previous download/restore/start thành công hoặc `RecoveryRequired`, không có false `RolledBack`.

T010 chỉ hoàn thành khi các process evidence này được ghi vào verification; không được coi layout trên giấy là PASS.
