# Feature Specification: Legacy Update Bridge

**Feature Branch**: `feat/legacy-generational-migration`

**Created**: 2026-12-02

**Status**: Ready for planning

**Input**: User description: "Cho phép released v1.12.4 auto-update trực tiếp lên một bridge release v1.13 mới bằng cùng asset với người dùng v1.13.1; chỉ hỗ trợ một bridge release, có migration an toàn, recovery và released-binary acceptance tests."

## Scope Clarification — 2026-12-03

Đây là bước chuyển tiếp một lần, chỉ phục vụ bridge **`v1.13.0`** cho released `v1.12.4`; outer identity `1.13.0`, nested identity `1.13.0-legacy`. Các release sau `v1.13.0` đều generation-only và không hỗ trợ flat migration; late `v1.12.4` phải dùng manual bridge fallback. Release gate ưu tiên đường update thành công và App thật kết nối được authenticated Owner sau migration; không mở rộng thêm hardening cho các process race/fault hiếm ngoài đường bắt buộc này. Các independent-review findings ngoài success path vẫn là accepted residual, không tuyên bố đã sửa. Trust/signature, exact PID cleanup, không production AppData/provider quota và manual recovery trước bootstrap giữ nguyên. Auto-update chỉ mở sau production-signed post-publish acceptance; identity `1.13.0` không được reuse nếu đã từng phân phối signed asset khác.

## Hotfix Addendum — 2026-12-04

Production `v1.13.0` xác nhận lỗi restart Owner: launch settings được ghi camelCase nhưng `OwnerControlClientFactory` và `GenerationalUpdateLauncher` deserialize bằng default case-sensitive options, khiến required paths null và `Process.Start` không có filename. `v1.13.0` đã chuyển lại prerelease để chặn latest update; `v1.12.4` là latest an toàn tạm thởi.

`v1.13.3` là **hotfix bridge replacement**, outer identity `1.13.3`, nested identity `1.13.3-legacy`; không sửa/replace immutable `v1.13.0` asset. Parser dùng chung phải case-insensitive và validate required launch settings trước process start. Acceptance bắt buộc phải chứng minh App restart Owner từ camelCase `owner-launch.json` sau khi Owner bị stop, không chỉ pass khi Owner đã healthy. `v1.13.3` chỉ chuyển full/latest sau production-signed post-publish restart acceptance; các accepted residuals trước đó vẫn giữ nguyên.

## Production Incident Addendum — 2026-12-05

`v1.13.3` đã bị thu hồi và không còn là release candidate được chấp nhận. Evidence restart Owner/downloaded asset trước đó không chứng minh released `v1.12.4` download → update → App start, cũng không chứng minh App cũ start sau rollback. Không chọn version hoặc mở release mới trước khi hai đường này đạt production acceptance.

Download package lớn không được giới hạn bởi tổng thởi gian cố định theo giả định tốc độ mạng. Request phải có header timeout hữu hạn, idle-read watchdog, cancellation, retry có backoff và resume bằng HTTP Range khi server hỗ trợ; dữ liệu đang tiến triển được phép tải lâu hơn 100 giây. Khi có `Content-Length`, số byte ghi đĩa phải khớp trước signature/manifest verification. Response không hỗ trợ resume hoặc thay đổi validator phải tải lại an toàn, không ghép hai versions của asset.

Automatic/manual recovery phải quarantine `owner-launch.json`, `current-generation.json` và role/epoch state của generation bị rollback mà không xóa DB/cấu hình ngưởi dùng; process legacy phải nhận đúng `ROUTER_BALANCING_DATA_DIRECTORY`. `RolledBack` chỉ được ghi sau khi released `v1.12.4` thật sự start và có readiness evidence. Restore-only test/NoLaunch phải báo `FilesRestored`, không được dùng làm bằng chứng App usable. Lỗi journal sau committed launch record không được rollback generation đã commit.

Release gate bổ sung: chạy released `v1.12.4` end-to-end qua network thật có throttle/stall/disconnect; xác nhận App mới có `Version`, `ApplicationDisplayVersion`, actual `FileVersion` khớp tag, authenticated Owner healthy và stable launch. Sau rollback phải start lại chính released App `v1.12.4`, xác nhận UI/proxy usable mà không reinstall. Local package/process-restart evidence không thay thế gate này.

## Prerelease Addendum — 2026-12-05

Ngưởi dùng chọn tạo **`v1.13.4` prerelease** để có production-signed artifact phục vụ acceptance. Đây là bridge replacement với outer `1.13.4`, nested `1.13.4-legacy`; không reuse identity `v1.13.3`. Prerelease không được chuyển full/latest và không mở auto-update trước khi T055 đạt. Quyết định này không rút lại các released-binary failures đã ghi và không phải tuyên bố production-ready.

## Clean-Runner Acceptance Addendum — 2026-12-06

Ngưởi dùng không thể tắt production App vì App đang phục vụ phiên làm việc. Acceptance tiếp theo chạy trên **GitHub Actions `windows-latest` runner sạch**, không phụ thuộc process/mutex/AppData trên máy ngưởi dùng và không yêu cầu đóng production App.

Workflow chạy bằng `workflow_dispatch`/`pull_request`, dùng chính signed `v1.13.4` prerelease và một standard Windows user có profile riêng để tránh elevated skip. Mỗi scenario phải có `succeeded: 1`, `skipped: 0` và evidence artifact; skip/no-files là failure. Một driver process nhỏ được build với **released `v1.12.4` Core binaries** phải gọi `GitHubAppUpdateService.DownloadUpdateAsync` qua network thật để tải outer asset và signature; không dùng current Core hoặc local ZIP làm thay thế. Released `v1.12.4` updater sau đó cài package đã tải. Hai đường bắt buộc:

1. Download → migrate → App `1.13.4-legacy` start, authenticated Owner healthy, actual App `FileVersion=1.13.4.0` và stable second launch.
2. Cùng download path với forced pre-commit Owner failure → rollback → released App `v1.12.4` start và `/health` trên đúng PID, không reinstall.

Runner chỉ dùng temporary install/state/AppData, exact PID cleanup, không provider quota và không production AppData. Logs/outcomes/hashes được upload làm workflow artifacts. Workflow evidence không tự promote release; `v1.13.4` vẫn prerelease và latest vẫn `v1.12.4` cho tới khi ngưởi dùng ra quyết định sau khi cả hai đường pass.

## Stale Generation Recovery Addendum — 2026-12-06

`v1.13.4` clean-runner acceptance không cover launch record cũ trên máy ngưởi dùng. Khi committed generation **không còn tồn tại**, root bootstrapper với valid `LegacyMigration/metadata.json` phải quarantine launch/role state rồi cho phép migration mới thay vì kẹt `RecoveryRequired`. Nếu generation vẫn tồn tại nhưng thiếu App/Owner hoặc record malformed/outside root, giữ `RecoveryRequired` và không tự migrate/quarantine để che mất evidence. `v1.13.4` là immutable; fix đi vào `v1.13.5` và phải có stale-state released-install acceptance trước khi đề xuất promote.

## Simulated Update Request Acceptance Addendum — 2026-12-06

Sau khi `v1.13.5` bị xóa khỏi Releases, acceptance tiếp theo là **giả lập update trên GitHub Actions**, không tạo hoặc promote release. Workflow publish App/Owner/Keeper `1.13.5` và bootstrapper từ source đang kiểm tra, tạo dual-format outer `1.13.5`/nested `1.13.5-legacy` bằng ephemeral test signing key, rồi chạy released `v1.12.4` updater trên temporary install/state với standard Windows user. Không dùng production signing key, production AppData hoặc provider quota.

Migration outcome `Committed` chỉ là điều kiện bắt đầu. Sau update phải lặp lại request acceptance của run `47657577707`: fake client gọi `/v1/chat/completions` qua Owner/Keeper mới tới fake HTTP provider; yêu cầu HTTP 200, marker `GENERATIONAL_REQUEST_OK`, đúng một upstream call, đúng provider authentication/path/model và App/Owner còn chạy. Request trước update và UI-loading readiness không thuộc phạm vi scenario này; không được suy ra toàn bộ App/update đã production-ready từ kết quả này. `releases/latest` giữ `v1.12.4` bất kể outcome.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Người dùng v1.12.4 cập nhật trực tiếp (Priority: P1)

Người dùng đang chạy released `v1.12.4` chọn cập nhật khi bridge release là latest. App cũ hoàn tất công việc theo update semantics hiện có, chuyển sang runtime mới và mở lại với cấu hình đã lưu. Người dùng không phải cài đặt thủ công hoặc hiểu generation layout.

**Why this priority**: Đây là đường nâng cấp chính hiện đang chặn toàn bộ người dùng `v1.12.4`.

**Independent Test**: Trên bản cài `v1.12.4` thật và dữ liệu tạm, chạy update bằng bridge asset và xác nhận app mới hoạt động, launch state hợp lệ, các process mới healthy và cấu hình vẫn tồn tại.

**Acceptance Scenarios**:

1. **Given** released `v1.12.4` và bridge release hợp lệ, **When** người dùng cập nhật, **Then** migration tạo đúng committed generation, app mới khởi động và các lần update sau dùng runtime mới.
2. **Given** migration đã thành công, **When** người dùng mở lại app từ shortcut cũ, **Then** app trong committed generation mở mà không chạy lại migration hoặc tạo thêm Owner.
3. **Given** migration thất bại trước commit sau khi bootstrapper đã chạy, **When** rollback hoàn tất, **Then** candidate bị dừng, uncommitted launch state bị xóa và released `v1.12.4` được khôi phục đúng hashes.
4. **Given** migration đã commit nhưng app mới chưa start được, **When** lỗi xảy ra, **Then** generation/Owner được giữ, trạng thái là `RecoveryRequired` và lần mở sau có thể retry app mới.

---

### User Story 2 - Người dùng v1.13.1 dùng cùng bridge asset (Priority: P1)

Người dùng đã ở `v1.13.1` nhận cùng bridge release. Họ được cập nhật bằng generational handoff hiện có mà không kích hoạt legacy migration hoặc mất kết nối ngoài semantics đã được chấp nhận.

**Why this priority**: Asset dùng chung không được sửa đường `v1.12.4` bằng cách làm hỏng đường update hiện tại.

**Independent Test**: Từ installation `v1.13.1` tạm, stage và handoff bằng bridge asset; xác nhận `Committed`, dispatch generation mới và Socket Owner/public connections được giữ theo contract hiện có.

**Acceptance Scenarios**:

1. **Given** runtime `v1.13.1`, **When** cùng bridge asset được cài, **Then** outer release identity được dùng, handoff commit và migration bootstrap không tự chạy.
2. **Given** outer hoặc nested payload bị sửa, **When** bất kỳ đường update nào chạy, **Then** package tương ứng bị từ chối trước side effect không kiểm soát.

---

### User Story 3 - Người dùng v1.12.4 cập nhật muộn (Priority: P2)

Sau khi latest chuyển sang release generation-only kế tiếp, người còn ở `v1.12.4` được hướng dẫn tải đúng bridge release và chạy migration thủ công thay vì nhận lỗi không rõ nguyên nhân.

**Why this priority**: Người dùng đã chọn chỉ một bridge release nên cần lối thoát rõ ràng cho các bản cài cũ còn tồn tại.

**Independent Test**: Từ trang release và tài liệu, người dùng tìm được bridge asset và hướng dẫn manual migration; chạy đường này trên dữ liệu tạm cho kết quả như auto-update.

**Acceptance Scenarios**:

1. **Given** bridge không còn là latest, **When** người dùng `v1.12.4` đọc hướng dẫn, **Then** họ tìm được direct link tới bridge và các bước migration thủ công an toàn.
2. **Given** bootstrapper không start được sau khi legacy updater đã copy payload, **When** người dùng chạy manual recovery theo hướng dẫn, **Then** released `v1.12.4` được khôi phục đúng hashes.

---

### Edge Cases

- Outer signature hợp lệ nhưng nested signature hoặc nested manifest bị sửa.
- Bootstrapper không start được sau khi legacy updater đã ghi đè entrypoint.
- Owner khởi tạo thất bại trước commit; rollback entrypoint cũng thất bại.
- App mới không start được sau commit hoặc outcome không ghi được.
- Người dùng mở lại shortcut cũ khi Owner đang healthy hoặc offline.
- Cùng package retry sau interruption; cùng release identity nhưng manifest khác.
- Người dùng ở phiên bản nguồn khác `v1.12.4`.
- Dung lượng bridge package lớn hơn release thường và download bị gián đoạn.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Chỉ released `v1.12.4` được chứng nhận cho auto-update trực tiếp sang bridge release; các phiên bản nguồn khác nằm ngoài phạm vi.
- **FR-002**: Bridge release phải dùng một asset hỗ trợ cả legacy update từ `v1.12.4` và generational update từ `v1.13.1`.
- **FR-003**: Legacy và migration payloads phải có release identities riêng, không cho phép cùng immutable identity trỏ tới hai manifest khác nhau.
- **FR-004**: Mọi package và payload được dùng phải được xác thực bằng trust root hiện có; thiếu/sai chữ ký hoặc hash phải dừng update.
- **FR-005**: Legacy migration chỉ được commit sau khi Owner/Keeper healthy và committed launch metadata đã được ghi. App, updater, bootstrapper và launch scripts phải đọc/ghi metadata trong cùng resolved state directory; App phải tạo authenticated Owner client từ record này.
- **FR-006**: Lỗi trước commit phải dừng candidate/Owner đã tạo, xóa uncommitted launch state và khôi phục released `v1.12.4` sau khi bootstrapper nhận quyền điều khiển.
- **FR-007**: Khoảng sau khi legacy updater copy payload nhưng trước khi bootstrapper start được phải có manual recovery khôi phục released `v1.12.4`; không tuyên bố automatic rollback cho khoảng này.
- **FR-008**: Lỗi sau commit phải giữ generation/Owner, báo `RecoveryRequired` và cho phép lần launch sau retry; không rollback generation đã commit.
- **FR-009**: Entrypoint cũ phải hoạt động như stable launcher khi có committed launch record hợp lệ và không chạy lại migration ở các lần mở sau.
- **FR-010**: Migration không được ghi đè legacy managed assemblies ngoài các entrypoint/runtime files được khai báo và có backup/restore tương ứng.
- **FR-011**: Retry với cùng package phải resume idempotently; cùng identity khác manifest phải bị từ chối hoặc quarantine.
- **FR-012**: Update từ `v1.13.1` phải giữ handoff, connection continuity và request ownership semantics hiện có; migration bootstrap không được tự chạy trong đường này.
- **FR-013**: Mọi process cleanup phải dùng exact identity/PID; không broad-kill process theo tên chung.
- **FR-014**: Logs/outcomes không được chứa API key, capability, request/response body hoặc private signing material.
- **FR-015**: Chỉ `v1.13.0` dùng dual-format cho flat migration từ `v1.12.4`; mọi release sau quay lại generation-only, không hỗ trợ flat migration và phải giữ manual `v1.13.0` bridge fallback cho người cập nhật muộn.
- **FR-016**: Release notes phải nêu package size lớn, một planned disconnect, vùng recovery trước bootstrapper và hướng dẫn manual fallback.
- **FR-017**: Acceptance phải dùng released binaries và dữ liệu tạm, không dùng production AppData hoặc real provider quota.
- **FR-018**: Không thay đổi exactly-once/crash semantics đã công bố; migration chỉ được phép một planned disconnect.

### Key Entities

- **Bridge Release**: Release duy nhất chứa cả legacy migration và generational update payloads.
- **Outer Release Identity**: Identity của generation được cài từ `v1.13.1`.
- **Migration Release Identity**: Identity riêng của generation được tạo từ `v1.12.4`.
- **Committed Launch Record**: Đường dẫn và package evidence cần để mở lại đúng generation đã commit.
- **Migration Outcome**: `Committed`, `RolledBack` hoặc `RecoveryRequired`, kèm thông tin chẩn đoán không nhạy cảm.
- **Legacy Backup**: Entrypoint/runtime files của released `v1.12.4` dùng cho pre-commit rollback và manual recovery.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: Acceptance từ released `v1.12.4` đạt app mới healthy, `OwnerControlClientFactory` mặc định tạo authenticated client và `GetStatus` thành công trong isolated state, second launch không tạo thêm Owner hoặc chạy lại migration.
- **SC-002**: 100% acceptance runs từ `v1.13.1` đạt `Committed` bằng cùng asset mà không thay đổi handoff semantics. **WAIVED 2026-12-06:** ngưởi dùng bỏ requirement này vì shipped `v1.13.1` release/cache không còn; không ghi nhận là PASS và không dùng binary thay thế.
- **SC-003**: 100% injected pre-commit failures sau khi bootstrapper chạy khôi phục đúng released `v1.12.4` hashes và không để candidate chạy sót.
- **SC-004**: 100% injected post-commit failures giữ generation/Owner và được retry ở lần launch sau.
- **SC-005**: 100% nested/outer tamper cases bị từ chối; không test nào ghi vào production AppData hoặc gọi real provider quota.
- **SC-006**: Manual fallback được hoàn tất bằng đúng bridge asset và manual recovery khôi phục 100% released entrypoint/runtime hashes trong acceptance fixture.

## Assumptions

- Người dùng nguồn chạy Windows x64 và released `v1.12.4` nguyên vẹn, có quyền ghi install root theo update model hiện tại.
- Người dùng chấp nhận một planned disconnect và bridge package lớn hơn bình thường.
- Chỉ một bridge release được duy trì ở dạng dual-format; người cập nhật muộn phải chủ động chọn bridge release theo hướng dẫn.
- Automatic rollback chỉ bảo đảm sau khi bootstrapper start được; trường hợp trước đó dùng manual recovery.
- Crash/reboot giữa migration không mở rộng cam kết exactly-once hiện có.
