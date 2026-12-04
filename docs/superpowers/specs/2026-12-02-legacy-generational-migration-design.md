# Thiết kế Legacy → Generational auto-update migration

**Trạng thái:** Approved — đầu vào cho Spec Kit; spec/plan/tasks trong `specs/` là nguồn sự thật triển khai.

## 1. Bối cảnh và mục đích

Released updater `v1.12.4` chỉ chấp nhận flat, self-contained ZIP rồi ghi đè install root và khởi chạy root `router-balancing.exe`. Released `v1.13.1` dùng generation bundle `App/Keeper/Owner + bundle.json`. Thử updater thật `v1.12.4` với ZIP `v1.13.1` cho kết quả exit 1: `Zip is not a self-contained build`; target không thay đổi.

Mục tiêu là **một bridge release được chỉ định** cho phép người dùng đang ở **released `v1.12.4`** bấm update như bình thường và chuyển sang generational runtime mà không cài thủ công. Cùng asset vẫn phải hoạt động khi người dùng đã ở `v1.13.1`.

Đây là planned migration một lần, được phép ngắt kết nối một lần. Sau migration, mọi update tiếp theo đi qua Socket Owner/Keeper generations. Người còn ở `v1.12.4` sau khi bridge ngừng là latest phải tải đúng bridge asset và chạy migration thủ công; các release sau quay lại generation-only package.

## 2. Goals

- Auto-update trực tiếp `v1.12.4` → release mới bằng chính released app/updater, không sửa hoặc thay binaries cũ.
- Cùng `router-balancing-v<version>-win.zip` hoạt động với cả legacy updater `v1.12.4` và generational updater `v1.13.1`.
- Giữ chữ ký fail-closed ở cả outer package và nested migration package; Owner độc lập revalidate bằng pinned release key.
- Stage vào immutable `Generations/<release-id>`, tạo Owner/launch records và khởi động App/Keeper/Owner thật.
- Nếu migration thất bại, không để người dùng trong bootstrap loop hoặc app không khởi động được: rollback entrypoint `v1.12.4` và dừng Owner/candidate đã khởi tạo.
- Acceptance test dùng released `v1.12.4` thật trên install root và AppData tạm, không dùng production AppData hoặc provider quota.

## 3. Non-goals và anti-goals

- Không yêu cầu hỗ trợ `v1.12.0`–`v1.12.3`; chỉ chứng nhận đường từ `v1.12.4`.
- Không duy trì dual-format cho mọi release: chỉ bridge release được chỉ định. Release sau quay lại generation-only và tài liệu phải chỉ rõ manual bridge fallback cho người cập nhật muộn.
- Không hỗ trợ mobile/macOS trong migration này.
- Không cam kết exactly-once sau crash/reboot/Socket Owner failure và không hứa zero-disconnect cho lần migration đầu.
- Không giải quyết bằng cách bỏ signature validation, replay request đã dispatch hoặc phát hành lại gói flat thiếu Keeper.
- Không dùng bridge `v1.12.5` hai chặng: `v1.12.4` luôn lấy latest nên người cập nhật muộn vẫn nhảy thẳng vào `v1.13`.
- Không phụ thuộc race với `router-balancing.exe.bak` mà legacy updater xóa ngay sau khi launch payload mới.

## 4. Các hướng đã cân nhắc

### Chọn: dual-format outer package + nested signed generation + single-file bootstrapper

Outer ZIP vừa là flat self-contained payload đối với `v1.12.4`, vừa là valid generation bundle đối với `v1.13.1`. Legacy root entrypoint là một bootstrapper chuyên trách, không phải MAUI app. Nested package giữ release identity riêng và được dùng cho migration thật.

Ưu điểm: đáp ứng auto-update trực tiếp và tái sử dụng generation staging/migration/Owner validation hiện có. Chi phí: package lớn hơn vì chứa nested full package; release workflow và rollback cần acceptance test nghiêm ngặt.

### Không chọn: migration utility chạy tay

Đơn giản và nhỏ hơn nhưng không đáp ứng yêu cầu auto-update người dùng đã chọn.

### Không chọn: chỉ thêm root App files vào generation ZIP

Có thể qua được `VerifySelfContained` nhưng app mới vẫn thiếu `owner-launch.json`, không tự migration và legacy updater có thể đã phá entrypoint cũ. Đây là sửa triệu chứng, không phải migration an toàn.

## 5. Package contract

Với release thường có ID `<release>` (ví dụ `1.13.2`), outer package và nested package có identity khác nhau:

- Outer: `releaseId=<release>`, dành cho update từ `v1.13.1`.
- Nested: `releaseId=<release>-legacy`, chỉ dành cho migration từ `v1.12.4`.

Hai identity tránh việc cùng `Generations/<release-id>` trỏ tới hai manifest/hash khác nhau. App/Keeper/Owner binaries cùng version nhưng outer generation có thêm migration files; đây là lý do bắt buộc tách identity.

Outer ZIP có dạng:

```text
router-balancing.exe                         # single-file migration bootstrapper
router-balancing.runtimeconfig.json
hostfxr.dll
<chỉ các runtime files tối thiểu của bootstrapper>
LegacyBackup/v1.12.4/
  router-balancing.exe
  router-balancing.deps.json
  router-balancing.runtimeconfig.json
  hostfxr.dll
LegacyMigration/
  package.zip                               # nested signed generation package
  package.zip.sig
  metadata.json                             # release ID và relative paths, không secret
LegacyRecovery.cmd                          # manual recovery nếu bootstrapper không start được
LegacyRecovery.ps1
App/                                        # payload cho người update từ v1.13.1
Keeper/
Owner/
bundle.json                                 # outer manifest, hash mọi file trong outer ZIP
```

Nested `package.zip` là generation bundle chuẩn với `App/Keeper/Owner + bundle.json`, `releaseId=<release>-legacy`. Nó không chứa bootstrapper hay chính nó.

Mọi outer file — gồm nested ZIP/signature, bootstrapper và LegacyBackup — phải có trong outer manifest hoặc bị generation validator từ chối. `metadata.json` không được quyết định trust root; public key vẫn lấy từ `GenerationTrustedReleaseKey.PublicKeyBase64`.

## 6. Runtime flow từ `v1.12.4`

1. App `v1.12.4` giữ nguyên flow hiện có: verify outer signature, drain, snapshot queue, launch legacy updater rồi quit.
2. Legacy updater thấy root runtimeconfig + `hostfxr.dll` hợp lệ, copy outer vào install root và launch root bootstrapper.
3. Bootstrapper chỉ đọc các relative paths đã chốt trong `LegacyMigration/metadata.json`; reject absolute path, traversal và reparse-point redirection.
4. Bootstrapper chạy shipped `App/RouterBalancing.Updater.exe --generation` với nested package và `<release>-legacy`. Updater verify nested signature, manifest và toàn bộ hashes rồi atomic rename vào `Generations/<release>-legacy`.
5. Bootstrapper chạy tiếp `--migrate-legacy` để start Owner + first Keeper, chờ health và ghi committed launch metadata. Mode mới `--defer-legacy-restore` ngăn updater tự launch lại root bootstrapper khi rollback.
6. **Commit point** là Owner/Keeper healthy và committed launch metadata đã được ghi. Khi đạt commit, bootstrapper start `Generations/<release>-legacy/App/router-balancing.exe`, ghi outcome không chứa secret rồi exit. Không cần watcher cho success vì legacy UI đã thoát và new App nằm ở path khác.
7. Nếu migration thất bại **trước commit**, updater dừng Owner/candidate và xóa launch records chưa commit. Bootstrapper launch restore watcher chờ đúng bootstrapper PID exit, khôi phục entrypoint `v1.12.4`, start legacy app rồi ghi outcome lỗi. Bootstrapper exit nonzero; không báo thành công.
8. Nếu App mới không start được hoặc outcome không ghi được **sau commit**, giữ Owner/generation đã commit, ghi `RecoveryRequired` bằng fallback tối thiểu và exit nonzero. Không giết Owner và không rollback một generation đã commit; lần launch sau retry stable launcher.
9. Ở mọi lần start sau đó, root bootstrapper trước hết kiểm tra committed launch record. Nếu hợp lệ, nó chain-load recorded App và exit mà không stage/migrate lại hoặc can thiệp Owner healthy. Record không hợp lệ không được phép tự chạy migration mới.

Restore watcher chỉ thao tác trên install root do bootstrapper truyền và chỉ start/stop exact PIDs. Không broad-kill process.

## 7. Rollback contract sau khi legacy updater đã ghi đè files

Legacy updater không giữ lại toàn bộ app cũ. Vì vậy:

- Bootstrapper phải publish **self-contained single-file** và chỉ được chiếm các root filenames đã khai báo. Nó không được ghi đè legacy managed assemblies như `RouterBalancing.Core.dll` hay `router-balancing.dll`.
- `LegacyBackup/v1.12.4` chứa chính entrypoint/deps/runtimeconfig/hostfxr từ released ZIP `v1.12.4`.
- Release test phải tính collision giữa outer root files và released `v1.12.4` root files. Mọi collision ngoài danh sách được phép đều fail packaging.
- Restore watcher khôi phục mọi collision từ LegacyBackup sau khi bootstrapper exit. Hash sau restore phải khớp released files.
- Nếu restore cũng thất bại, outcome phải là `RecoveryRequired`, giữ journal và viết error log; không đánh dấu `RolledBack`/khởi động thành công giả.

Rollback tự động chỉ bắt đầu sau khi bootstrapper nhận quyền điều khiển. Nếu legacy updater đã copy payload nhưng `Process.Start` bootstrapper thất bại, không có code nào trong bootstrapper chạy để tự restore. Với khoảng này, `LegacyRecovery.cmd/.ps1` phải khôi phục được entrypoint `v1.12.4` từ LegacyBackup khi người dùng chạy thủ công; legacy updater giữ `.bak` khi launch ném exception nhưng thiết kế không dựa vào file đó. Acceptance test mô phỏng start failure và kiểm tra manual recovery, không tuyên bố automatic rollback cho khoảng trước bootstrapper.

## 8. Runtime flow từ `v1.13.1`

`v1.13.1` dùng chính asset outer:

1. `GenerationalUpdateLauncher` truyền `<release>` như bình thường.
2. Updater verify outer signature và stage toàn bộ outer payload vào `Generations/<release>`.
3. Manifest outer bao phủ mọi migration files nên validator không có unmanifested payload.
4. Owner revalidate outer package/manifest rồi thực hiện handoff hiện có. Bootstrapper và nested package chỉ là dữ liệu inert trong generation mới, không được tự chạy.

## 9. Thành phần thay đổi dự kiến

- Thêm console project `src/RouterBalancing.LegacyMigrationBootstrap`:
  - `AssemblyName=router-balancing` để apphost/runtimeconfig có đúng tên legacy updater mong đợi.
  - Self-contained single-file `win-x64`; nullable/implicit usings giữ nguyên.
  - Tách process orchestration khỏi path/result validation để unit test không cần chạy GUI.
  - Có `Migrate` và `StableLaunch` modes; committed launch record được ưu tiên chain-load trước mọi migration logic.
  - Hỗ trợ state directory cô lập qua `ROUTER_BALANCING_DATA_DIRECTORY`; production mặc định `%AppData%/router-balancing`.
  - Ghi outcome/PID phục vụ acceptance mà không chứa secret; không dùng test-only backdoor trong production artifact.
- `RouterBalancing.Updater/Program.cs`: thêm `--defer-legacy-restore`; rollback vẫn stop Owner/xóa uncommitted records nhưng không launch root entrypoint khi flag này có mặt.
- `scripts/publish-generation.ps1`: thêm cơ chế AdditionalPayloadDirectory để hash mọi migration files vào outer manifest, giữ immutable publish và chống overwrite.
- Release workflow/scripts: build nested bundle, sign nested ZIP, compose outer bootstrapper/LegacyBackup/nested payload, tạo outer manifest sau mọi binary signing, rồi sign outer ZIP.
- Không đổi public request/handoff semantics và không mở quyền mới cho updater.

## 10. Security và failure handling

- Outer signature được app hiện tại verify; nested signature được new Updater và Owner verify độc lập. Thiếu/sai signature đều abort.
- Optional Authenticode signing phải xảy ra trước khi tạo manifest tương ứng.
- Nested/outer package có signed manifest khác nhau; không reuse release ID cho hai payloads.
- Không log capability, API key, request/response body hoặc private signing material. Public key không phải secret.
- Reject path traversal, symlink/reparse point, duplicate release khác manifest và cross-volume staging theo contract hiện có.
- Restore/launch chỉ dùng exact PID/path, không diệt process theo tên chung.
- Bootstrapper outcome phân biệt `Committed`, `RolledBack`, `RecoveryRequired`; mọi exception phải có log và nonzero exit phù hợp.

## 11. Verification bắt buộc

### Unit/integration

- Bootstrapper argument/path validation, success/failure outcome và exact process commands.
- `--defer-legacy-restore` không launch bootstrapper khi rollback nhưng vẫn cleanup Owner/records.
- Outer/nested signature, release identity, manifest coverage và collision checks.
- Current generation tests giữ nguyên behavior.

### Released-binary acceptance trên thư mục tạm

1. **Baseline reproduction:** released `v1.12.4` vẫn từ chối `v1.13.1` như evidence hiện có.
2. **Legacy success:** released app/updater `v1.12.4` xử lý outer package, bootstrapper stage nested generation, Owner/Keeper healthy, launch record trỏ `<release>-legacy`, App mới `FileVersion` đúng và Owner sống sau UI detach.
3. **Generational success:** shipped updater `v1.13.1` stage/commit outer với `<release>` và handoff `Committed`.
4. **Nested signature tamper:** outer hợp lệ nhưng nested bị tamper trong test fixture phải abort trước Owner side effect; legacy entrypoint được khôi phục.
5. **Injected Owner failure:** sau khi đã tạo candidate, failure phải kill exact candidate/Owner, xóa uncommitted records và khôi phục released `v1.12.4` hashes; không bootstrap loop.
6. **Restore failure:** fault injection phải ra `RecoveryRequired`, không giả `RolledBack`.
7. **Second launch:** root bootstrapper chain-load committed App, không stage lại, không tạo thêm Owner và không can thiệp generation healthy.
8. **Post-commit launch failure:** giữ Owner/generation, báo `RecoveryRequired`; lần launch sau retry App thành công.
9. **Pre-bootstrap start failure:** `LegacyRecovery.cmd` khôi phục đúng released hashes khi chạy thủ công.
10. **Duplicate/retry:** cùng nested package được resume; cùng ID khác manifest bị reject/quarantine.
11. **Post-publish:** tải đúng assets từ GitHub, verify outer SHA256/signature/provenance, nested signature/manifest và chạy lại legacy + generational acceptance trên temp roots.

Mọi process test dùng APPDATA/LOCALAPPDATA/state directories tạm và fake provider; không dùng production AppData hoặc real LLM quota. UI tests chỉ stop exact PIDs được ghi trong outcome.

## 12. Release và rollout

- Triển khai trên feature worktree, qua Spec Kit tasks và TDD RED→GREEN.
- Release candidate phải pass full .NET suite, Windows build, Go test/vet, independent review và hai released-binary acceptance paths.
- Bridge target là `v1.13.2` theo Addendum 2026-12-03. Không rewrite signed asset đã phân phối; trước packaging phải xác minh identity chưa từng có public payload khác và dừng nếu cần chọn identity mới.
- Chỉ bridge release dùng dual-format. Release ngay sau đó quay lại generation-only package; release notes của bridge và các bản sau phải giữ direct link tới bridge cùng hướng dẫn chạy migration thủ công cho người `v1.12.4` cập nhật muộn.
- Giới hạn package size, vùng rollback trước bootstrapper và manual recovery phải ghi rõ; migration từ `v1.12.4` được phép một planned disconnect.

## 13. Addendum 2026-12-03 — launch-state fix và bridge `v1.13.2`

### Vấn đề mới được xác nhận

Production `v1.13.1` có thể mở App nhưng `OwnerEventRelay` ném `Owner is offline and launch settings are missing` khi cả role record và `owner-launch.json` đều không có. `D:\a\...` trong stack trace chỉ là source path trong PDB của GitHub Actions, không phải runtime hardcode. App, updater và generated launch scripts phải dùng cùng runtime state directory; chỉ kiểm Owner `/health` hoặc process PID chưa chứng minh App dùng được authenticated control-plane.

### Quyết định đã được người dùng duyệt

- Chỉ **`v1.13.2`** là flat-to-generation bridge duy nhất cho released `v1.12.4`; outer identity `1.13.2`, nested identity `1.13.2-legacy`.
- Các release sau `v1.13.2` đều generation-only và không hỗ trợ flat migration. Late `v1.12.4` phải dùng direct bridge link/manual migration, không dùng latest generation-only.
- Người dùng đã thu hồi các release `1.13+` và auto-update vẫn bị khóa cho tới khi có production-signed post-publish acceptance. Trước packaging phải kiểm `v1.13.2` chưa từng phân phối một signed asset khác; nếu đã từng có, dừng để quyết định identity mới thay vì rewrite immutable release.
- Không để App tự suy ra Owner từ payload không được xác thực và không tạo `owner-launch.json` giả để che exception.

### Thay đổi tối thiểu

1. `OwnerControlClientFactory`, `GenerationalUpdateLauncher` và generated/current-generation launch scripts dùng cùng `StoragePathProvider.GetDataDirectory()` hoặc resolver PowerShell tương đương cho `ROUTER_BALANCING_DATA_DIRECTORY`.
2. Initial/migration updater truyền state directory nhất quán; child App/Owner giữ environment override khi chạy isolated acceptance.
3. Durable signed package/signature và committed launch records được ghi trước App launch như flow hiện có. Lỗi record vẫn đi recovery, không launch Owner chưa xác thực.
4. Released-binary acceptance bổ sung `OwnerControlClientFactory` mặc định đọc isolated state và thực hiện authenticated `GetStatus`; đây là regression bắt buộc phải RED trước production fix.

### Verification và rollout

- Chạy focused/full .NET suites và released `v1.12.4` → `1.13.2-legacy` acceptance với App control-plane assertion.
- Giữ generational handoff acceptance cho cùng outer asset; không thay đổi request/exactly-once semantics.
- Chưa mở auto-update hoặc publish khi chưa có production-signed outer/nested hashes, package size, provenance và post-publish acceptance trên temp roots.
- Các accepted residuals trước addendum vẫn được giữ trong `verification.md`; addendum này chỉ sửa missing/mismatched launch state trên required success path.
