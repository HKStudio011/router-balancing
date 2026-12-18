# Feature Specification: Component-Aware Update

**Feature Branch**: `feat/component-aware-update`

**Created**: 2026-12-07

**Status**: Approved design, chưa implementation

**Input**: Tổng hợp các vấn đề đã khảo sát và thảo luận với người dùng về fresh-extract startup, component lifetime, selective update, rollback bằng previous GitHub release, Dataset Export, Start with Windows, update progress và cleanup.

## Mục tiêu và phạm vi

Thay cơ chế bridge outer/nested/LegacyBackup bằng một package có manifest theo component. Người dùng mới giải nén phải start được App; người dùng cũ update xong phải tiếp tục dùng được App và các chức năng đã bật. Updater phải biết component nào được phép thay đổi, process nào được giữ sống, cách start/health-check và cách khôi phục đúng component từ previous GitHub release.

Không dùng `Committed`, process tồn tại hoặc public `/health` làm điều kiện duy nhất để gọi update thành công. Thành công phải bao gồm UI sẵn sàng và request thật qua fake provider.

## User Scenarios & Testing *(mandatory)*

### User Story 1 — Fresh install và một entry point (Priority: P1)

Người dùng tải package, giải nén vào thư mục mới và mở `router-balancing.exe` mà không cần hiểu App/Owner/Keeper hoặc launch metadata.

**Why this priority**: Nếu fresh install không hoạt động thì mọi update/recovery đều vô nghĩa.

**Independent Test**: Trên Windows user thường với AppData sạch, mở duy nhất root entry point; App/Owner/Keeper tự start/attach, UI vượt loading và fake request thành công.

**Acceptance Scenarios**:

1. **Given** package mới và AppData sạch, **When** người dùng mở `router-balancing.exe`, **Then** App/Owner/Keeper sẵn sàng mà không cần start từng process và không yêu cầu `owner-launch.json` cũ.
2. **Given** runtime role/epoch/named-pipe state cũ bị hỏng nhưng DB/settings còn tốt, **When** App start, **Then** runtime mới được tạo, dữ liệu người dùng được giữ và App không treo loading vô hạn.
3. **Given** payload hoặc dependency không hợp lệ, **When** App start, **Then** người dùng thấy lỗi và hướng xử lý rõ ràng thay vì màn hình loading vô hạn.

---

### User Story 2 — Update đúng component và giữ process cần thiết (Priority: P1)

Một release có thể chỉ thay App, Keeper, Owner hoặc một tổ hợp. Updater chỉ được thay đổi component được khai báo trong manifest và phải giữ các process/socket còn dùng được.

**Why this priority**: Đây là ràng buộc cốt lõi của generational runtime và là phần flat update không giải quyết được.

**Independent Test**: Chạy từng loại update riêng; kiểm file manifest, PID, public listener, request ownership và component version trước/sau.

**Acceptance Scenarios**:

1. **Given** App-only release, **When** update chạy, **Then** chỉ App được thay; Owner/Keeper giữ nguyên PID và public socket, App mới sẵn sàng.
2. **Given** Keeper-only release, **When** update chạy, **Then** Owner hiện tại điều phối handoff, Keeper cũ drain trước khi retire và App/Owner không bị thay ngoài manifest.
3. **Given** Owner-only release, **When** update chạy, **Then** người dùng thấy planned disconnect, Owner mới reconnect Keeper và public listener trước khi mở lại ingress.
4. **Given** release kết hợp, **When** update chạy, **Then** backend tương thích sẵn sàng trước và App entry point được xử lý cuối cùng.
5. **Given** component không có `changed=true`, **When** update chạy, **Then** file và process của component đó không bị copy, xóa, stop hoặc restart.

---

### User Story 3 — Migration từ `v1.12.4` và rollback có thật (Priority: P1)

Người dùng đang chạy released `v1.12.4` update lên runtime mới. Nếu update hoặc startup thất bại, hệ thống tải previous release từ GitHub thay vì nhét previous binaries vào update ZIP.

**Why this priority**: Released updater cũ chỉ copy và start, nên startup guard/rollback phải được thiết kế riêng cho lần chuyển đầu.

**Independent Test**: Trên temporary released `v1.12.4` install/state, chạy success và forced startup failure; success phải dùng được runtime mới, failure phải tải đúng previous release và mở lại App cũ.

**Acceptance Scenarios**:

1. **Given** previous release tồn tại và signature hợp lệ, **When** update thành công, **Then** component runtime mới phải xác nhận App sẵn sàng bằng acceptance evidence; release không còn đóng gói `LegacyMigration/package.zip`, `.sig` hoặc `LegacyBackup/v1.12.4` (user ruling 2026-12-17).
2. **Given** candidate đã ghi vào install root nhưng App mới không sẵn sàng, **When** migration guard xử lý lỗi, **Then** guard tải đúng previous-tag, verify signature, xóa failed payload theo manifest và mở lại `v1.12.4`.
3. **Given** lỗi trước khi install root bị thay đổi, **When** update dừng, **Then** App hiện tại được start lại mà không cần tải lại previous release.
4. **Given** previous release bị thiếu, mất mạng hoặc signature sai, **When** rollback được yêu cầu, **Then** outcome là `RecoveryRequired`, không giả `RolledBack`.
5. **Given** hai release có updater implementations khác nhau, **When** update A→B chạy, **Then** updater của B là process thực hiện update và updater của A không phải là dependency; forced B-updater crash được supervisor phát hiện và gọi recovery.

---

### User Story 4 — Giữ Dataset Export và Start with Windows (Priority: P1)

Người dùng đã bật Dataset Export và Start with Windows trước update phải giữ được cả setting lẫn hành vi sau update.

**Why this priority**: Request thành công không đồng nghĩa prompt/response được lưu hoặc App tự start được ở lần đăng nhập tiếp theo.

**Independent Test**: Bật cả hai settings trước update; tạo prompt/response trước/trong/sau update, restart process và đăng xuất→đăng nhập Windows.

**Acceptance Scenarios**:

1. **Given** Dataset Export được bật với custom path, **When** update hoàn tất, **Then** setting/path được giữ và prompt/response cũ không bị xóa hoặc ghi đè.
2. **Given** request hoàn tất khi App UI đóng, **When** dataset được đọc lại, **Then** prompt/response xuất hiện đúng một lần.
3. **Given** Keeper bị retire sau response, **When** dataset được đọc lại, **Then** writer đã drain hoặc timeout được báo lỗi rõ, không mất âm thầm.
4. **Given** App/Keeper restart, **When** cùng dữ liệu được đọc, **Then** không có record trùng và record mới được append.
5. **Given** `startWithWindows=true` trước update, **When** người dùng đăng xuất→đăng nhập, **Then** registry mở đúng entry point tồn tại, App sẵn sàng và fake request thành công.

---

### User Story 5 — Tiến trình và cleanup rõ ràng (Priority: P2)

Người dùng biết updater đang ở bước nào, còn bao nhiêu việc hay lỗi gì; sau update không còn file/process rác có thể phá lần chạy tiếp theo.

**Why this priority**: Không có progress thì người dùng không phân biệt được update đang chạy hay treo; cleanup sai có thể làm App kế tiếp không start được.

**Independent Test**: Theo dõi progress từ precheck tới readiness và kiểm staging/candidate/shadow/runtime sau mọi terminal state.

**Acceptance Scenarios**:

1. **Given** update đang chạy, **When** App cũ còn mở hoặc đã thoát, **Then** progress vẫn hiển thị phase, byte/% khi biết, timestamp và lỗi cụ thể.
2. **Given** update thành công, **When** readiness được xác nhận, **Then** staging/candidate/shadow được dọn và chỉ payload cần thiết được giữ.
3. **Given** update thất bại hoặc rollback, **When** kết thúc xử lý, **Then** failed payload được xóa theo manifest, không xóa DB/settings/dataset và không còn candidate process.

---

### Edge Cases

- Previous release bị xóa trong khi nó là rollback candidate.
- Update gặp mất mạng trước copy, sau copy hoặc trong rollback download.
- Owner mới không reconnect được Keeper cũ.
- Keeper candidate thành công response nhưng Dataset writer chưa drain.
- Release chỉ chứa metadata hoặc thiếu component entry point/hash.
- Update bị hủy trong lúc còn queued/in-flight request.
- Runtime state hỏng nhưng DB/settings/dataset vẫn tốt.
- App start sau update nhưng registry trỏ vào entry point không còn tồn tại.
- Rollback start được process nhưng UI/request vẫn không dùng được.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Package phải có root entry point tự start/attach được App/Owner/Keeper mà không yêu cầu launch record cũ hoặc thao tác thủ công từng process.
- **FR-002**: Package phải có signed manifest mô tả release ID, component versions, changed components, file lists/hashes, protocol compatibility và readiness requirements.
- **FR-003**: Updater chỉ được stage/copy/delete/restart component có `changed=true`; các component còn lại phải nguyên vẹn.
- **FR-004**: App-only update phải giữ Owner/Keeper và public socket; Keeper-only update phải dùng Owner-controlled handoff hiện có.
- **FR-005**: Owner-only update phải có planned disconnect, drain, start Owner và reconnect Keeper trước khi mở lại ingress; không được tuyên bố zero downtime.
- **FR-006**: Combined update phải hoàn tất backend tương thích trước và App entry point sau cùng.
- **FR-007**: Trước update phải xác định previous-tag và xác nhận previous package/signature còn khả dụng trên GitHub; thiếu rollback source thì không bắt đầu update.
- **FR-008**: Rollback phải tải và verify previous package từ GitHub, chỉ restore component bị lỗi và không nhét previous binaries vào update ZIP.
- **FR-009**: `RolledBack` chỉ được ghi khi previous package đã được tải/verify từ GitHub, restore đúng component, runtime tạm được dọn sạch và process cũ start với owned `/health`; không yêu cầu UI/CDP evidence cho previous stable. Fake-provider request và interactive UI acceptance được kiểm riêng; lỗi khôi phục phải là `RecoveryRequired`.
- **FR-010**: Mọi update từ runtime mới phải chạy updater từ package vừa tải sau khi signature và manifest/hash được verify, không dùng installed/shadow updater làm source of truth; điều này cho phép updater tự update giữa các release. Riêng hop đầu từ released `v1.12.4` được phép delegate một lần tới included migration guard vì released updater chỉ copy/start.
- **FR-011**: DB/settings/providers/client keys/dataset phải được giữ; runtime role/epoch/named-pipe state phải được tạo mới khi cần và không được chặn khởi động.
- **FR-012**: Dataset Export phải lưu prompt/response đúng một lần cho request trước/trong/sau update và drain trước Keeper retire hoặc báo lỗi timeout rõ ràng.
- **FR-013**: Start with Windows phải giữ setting và trỏ vào entry point tồn tại; phải có Windows-logon acceptance.
- **FR-014**: Progress phải hiển thị precheck, download, verification, extraction, drain, component updates, startup/readiness, rollback và terminal outcome kể cả khi App cũ đã thoát.
- **FR-015**: Cleanup phải giới hạn theo manifest/PID; xóa staging/candidate/shadow khi an toàn, không xóa dữ liệu người dùng hoặc broad-kill theo tên process.
- **FR-016**: Update phải chặn request mới và chờ queued/in-flight về 0 trước khi restart component tương ứng; nếu hủy/timeout thì tiếp tục version cũ, không xóa request.
- **FR-017**: Logs/outcomes không được chứa API key, capability, private signing material hoặc prompt/response body.
- **FR-018**: Acceptance phải dùng temporary install/state/AppData, standard Windows user và fake provider; không dùng production AppData hoặc real provider quota. UI scenarios phải chạy trong interactive Windows session thật (RDP loopback `/IT` trên ephemeral runner hoặc Windows VM), không chấp nhận credential-only process làm UI evidence.
- **FR-019**: Mọi production behavior change phải có failing test trước implementation và passing evidence sau implementation.
- **FR-020**: Không được promote full/latest nếu bất kỳ required acceptance nào bị skip, thiếu artifact hoặc chỉ chứng minh process health/fake response. Prerelease chỉ để manual acceptance có thể được tạo theo quyết định trực tiếp của ngưởi dùng, phải ghi rõ limitations và không được xem là production-ready.
- **FR-021**: Package updater phải có supervisor độc lập theo dõi process exit/readiness và gọi recovery khi updater crash; updater không được tự chứng nhận thành công hoặc tự khôi phục chính mình khi không còn chạy được.
- **FR-022**: RPM/TPM của cùng client key phải dùng một fixed window 60 giây trong shared SQLite cho mọi Keeper generation. Admission và token completion ở old/new generation phải cộng vào cùng window bằng transaction ngắn nguyên tử theo key; rollover giữ nguyên retry-after, không được reset quota khi handoff/restart.

### Key Entities

- **Component Update Manifest**: Release ID, changed components, file hashes, component/protocol versions và readiness contract.
- **Component**: `App`, `Keeper` hoặc `Owner`; có payload, process identity, lifetime và recovery boundary riêng.
- **Previous Release Descriptor**: Previous-tag, ZIP/signature URLs và production trust root dùng cho rollback.
- **Migration Guard**: Entry point tạm thởi cho lần chuyển từ `v1.12.4`, start/check App mới và điều phối rollback.
- **Update Outcome**: `InProgress`, `Committed`, `RolledBack` hoặc `RecoveryRequired`; chỉ chuyển terminal sau readiness evidence.
- **Persistent Data vs Runtime State**: DB/settings/dataset được giữ; role/epoch/named-pipe/staging state được tạo lại hoặc dọn theo manifest.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: 100% fresh-extract scenarios start bằng một entry point, UI sẵn sàng và fake request thành công mà không có launch record cũ.
- **SC-002**: 100% component update scenarios chỉ thay component trong manifest; PID/socket/component không được chọn không bị ảnh hưởng sai.
- **SC-003**: 100% forced pre-commit/startup failures restore đúng previous component hoặc báo `RecoveryRequired`; không có false `RolledBack`.
- **SC-004**: 100% prompt/response fixtures trước/trong/sau update tồn tại đúng một lần; không overwrite, duplicate hoặc mất âm thầm.
- **SC-005**: 100% Windows-logon scenarios với `startWithWindows=true` start App và fake request thành công.
- **SC-006**: Mọi update/rollback phase có progress và lỗi/actionable diagnostics; không có khoảng im lặng sau App thoát.
- **SC-007**: Sau mọi terminal state, không còn candidate process, staging/shadow hoặc failed payload ngoài danh sách được phép giữ; DB/settings/dataset không bị xóa.
- **SC-008**: Update package không chứa nested previous-generation package hoặc LegacyBackup; dung lượng thật được đo và ghi release notes.
- **SC-009**: Full required acceptance có `failed: 0`, `skipped: 0` và đủ artifacts cho từng scenario trước quyết định promote full/latest. Prerelease manual-test không được dùng làm bằng chứng đã đạt tiêu chí này.
- **SC-010**: Full .NET suite, Windows Release build và independent review đạt trước khi xin quyết định release riêng.

## Non-goals và ràng buộc

- Không cam kết zero-downtime cho Owner-only update.
- Không cam kết rollback khi offline hoặc previous GitHub release không còn.
- Không giữ outer+nested+LegacyBackup hoặc permanent updater-first/versioned-installer architecture.
- Không đồng nhất Dataset Export với `RequestJournalWriter`; journal/stats relay chỉ được sửa nếu có reproduction riêng.
- Không thay request/handoff semantics ngoài những gì component update cần.
- Không tạo worktree trừ khi người dùng yêu cầu.
- Không tự động promote release khi acceptance xanh; release là quyết định riêng của người dùng.

## Assumptions

- Người dùng chấp nhận một planned disconnect cho Owner update và migration.
- Previous GitHub releases được giữ cho tới khi không còn là rollback candidate.
- Người dùng chấp nhận migration guard nhỏ cho lần chuyển từ `v1.12.4` vì released updater không có startup health-check.
- Windows x64 desktop là target của acceptance đầu tiên.
- Fake provider thay mọi real provider call trong acceptance; production App/state không bị tác động.
