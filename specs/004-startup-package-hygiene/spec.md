# Feature Specification: Startup và Vệ Sinh Package

**Feature Branch**: `004-startup-package-hygiene`

**Created**: 2026-12-25

**Status**: Approved — người dùng phê duyệt ngày 2026-12-25, đã xác nhận “fast start” là root entry point

**Input**: Người dùng muốn bản release kế tiếp xử lý cửa sổ terminal khi khởi động, icon cho root entry point của app (“fast start”), và loại bỏ thư viện/file dư thừa làm package lớn bất thường. Phạm vi không thay đổi hành vi proxy, provider, cập nhật hay dữ liệu người dùng.

## User Scenarios & Testing *(mandatory)*

### User Story 1 — Khởi động không hiện cửa sổ terminal (Priority: P1)

Người dùng mở ứng dụng từ điểm khởi động của package hoặc từ cấu hình khởi động cùng Windows. Ứng dụng đi vào trạng thái sẵn sàng như bình thường, không để lại cửa sổ terminal/PowerShell/controller gây khó hiểu. Nếu khởi động thất bại, người dùng vẫn nhận được thông báo hoặc nhật ký chẩn đoán đủ để biết nguyên nhân.

**Why this priority**: Đây là lỗi người dùng gặp ngay lần chạy đầu tiên và dễ bị hiểu nhầm là ứng dụng lỗi hoặc mã độc.

**Independent Test**: Mở package theo đường khởi động thông thường trên Windows sạch; quan sát trong toàn bộ thời gian khởi động, xác nhận không có cửa sổ terminal hiện hoặc tồn tại sau khi ứng dụng sẵn sàng; lặp lại với trường hợp khởi động lỗi để bảo đảm lỗi không bị che mất.

**Acceptance Scenarios**:

1. **Given** package đã giải nén và chưa chạy, **When** người dùng mở điểm khởi động thông thường, **Then** ứng dụng khởi động đến sẵn sàng mà không để cửa sổ terminal hiện diện trong hoặc sau quá trình đó.
2. **Given** ứng dụng đang chạy và người dùng đóng ứng dụng hoặc thoát hẳn, **Then** không còn cửa sổ terminal nào của lần khởi động đó tồn tại.
3. **Given** việc khởi động thất bại trước khi giao diện sẵn sàng, **When** người dùng thử mở ứng dụng, **Then** lỗi được báo qua kênh nhìn được hoặc file chẩn đoán độc lập, không yêu cầu người dùng đọc terminal.
4. **Given** ứng dụng được cấu hình khởi động cùng Windows, **When** người dùng đăng nhập, **Then** ứng dụng khởi động đúng mà không cần thao tác thủ công và không hiện cửa sổ terminal.

---

### User Story 2 — Root entry point có đúng nhận diện ứng dụng (Priority: P2)

Người dùng thấy icon của Router Balancing tại root entry point dùng để khởi động nhanh app (“fast start”) và tại các nơi Windows suy ra từ entry/shortcut đó, thay vì icon chung hoặc icon script. Việc nhận diện nhất quán với icon tray, icon cài đặt và icon ứng dụng hiện có.

**Why this priority**: Icon sai làm giảm độ tin cậy của bản release nhưng không chặn chức năng chính; đây là phần hoàn thiện trải nghiệm sau khi đường khởi động đã đúng.

**Independent Test**: Tạo hoặc kích hoạt điểm khởi động cùng Windows, mở nơi Windows hiển thị shortcut/entry đó và kiểm tra icon; đối chiếu với icon tray và icon ứng dụng.

**Acceptance Scenarios**:

1. **Given** người dùng bật khởi động cùng Windows, **When** xem entry được tạo, **Then** entry hiển thị icon Router Balancing ở kích thước mà Windows sử dụng.
2. **Given** package được giải nén vào thư mục mới, **When** người dùng tạo shortcut từ điểm khởi động của package, **Then** shortcut giữ icon đúng sau khi copy hoặc cập nhật.
3. **Given** ứng dụng đã cập nhật sang đường dẫn mới, **When** khởi động cùng Windows được đồng bộ lại, **Then** entry trỏ đúng điểm khởi động hiện tại và vẫn có icon đúng.

---

### User Story 3 — Package chỉ chứa thành phần cần thiết (Priority: P1)

Người tải bản release nhận một package nhỏ hơn mốc 1.13.6, không chứa mã nguồn frontend, thư viện học máy không được sử dụng, thư mục phát triển hoặc file thừa. Các thành phần bắt buộc để ứng dụng, Owner, Keeper, updater, sidecar và giao diện chạy vẫn đầy đủ.

**Why this priority**: Package 1.13.6 khoảng 312 MB với hơn 3.100 manifest entry; nếu có file dư thì đây là lãng phí tải, cài đặt và tăng bề mặt cần kiểm toán. Đồng thời việc tinh gọn phải không làm hỏng release đang hoạt động.

**Independent Test**: Đóng gói một bản release mới từ nguồn sạch, kiểm tra danh sách file so với danh sách cấm và danh sách bắt buộc, đo dung lượng và chạy smoke test khởi động cùng request qua provider giả.

**Acceptance Scenarios**:

1. **Given** package release được đóng từ mã nguồn hiện tại, **When** kiểm tra nội dung, **Then** không có thư mục phát triển frontend, runtime không dùng đến hoặc file sinh ra ngoài danh sách cho phép.
2. **Given** package đã tinh gọn, **When** ứng dụng được khởi động từ package đó, **Then** App, Owner, Keeper, updater, sidecar và request qua provider giả vẫn hoạt động như bản chưa tinh gọn.
3. **Given** một file bị cấm xuất hiện lại trong build sau này, **When** chạy guard đóng gói, **Then** quá trình đóng gói báo lỗi và nêu đường dẫn vi phạm.
4. **Given** release mới và release 1.13.6, **When** so sánh dung lượng, **Then** release notes ghi số đo thật, thành phần đã loại bỏ và mức giảm; không ghi nhận ước lượng.

---

### Edge Cases

- Điểm khởi động là file thực thi, script launcher, shortcut hoặc entry registry; mỗi đường có thể hiển thị cửa sổ hoặc icon khác nhau.
- Ứng dụng khởi động nhanh, khởi động chậm cần migration, hoặc thất bại trước khi UI sẵn sàng; terminal không được biến lỗi thành im lặng.
- Windows có thể giữ icon cache cũ sau khi thay icon; spec yêu cầu nhận diện đúng ở entry mới, không yêu cầu ghi đè cache hệ thống.
- File bị cấm có thể nằm trong payload phụ thuộc hoặc được kéo bởi package chuyển tiếp; guard phải kiểm tra cả cây package cuối, không chỉ thư mục build app.
- Tinh gọn có thể vô tình xóa native asset, satellite assembly, WebView runtime, sidecar hoặc file update cần thiết; phải có smoke test và danh sách bắt buộc.
- Package cũ còn residue từ bản trước có thể chứa `vite-project`; release mới phải không mang residue đó và guard phải phát hiện nếu updater còn giữ lại.
- Dung lượng giảm có thể đến từ runtime tự chứa; không loại bỏ runtime cần thiết chỉ để đạt chỉ số.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Hệ thống phải không hiện cửa sổ terminal/PowerShell/controller trong đường khởi động thông thường của người dùng cuối; nếu cần thông báo khởi động, phải dùng giao diện ứng dụng hoặc file chẩn đoán.
- **FR-002**: Mọi cửa sổ hỗ trợ khởi động tạm thời, nếu còn tồn tại về mặt kỹ thuật, phải tự đóng khi ứng dụng sẵn sàng, khi khởi động thất bại hoặc khi người dùng đóng ứng dụng; không để terminal mồ côi sau process chính.
- **FR-003**: Lỗi khởi động phải vẫn quan sát được qua thông báo hoặc file chẩn đoán độc lập với terminal; việc ẩn cửa sổ không được làm mất nguyên nhân lỗi.
- **FR-004**: Root entry point (“fast start”) và shortcut/entry Windows suy ra từ nó phải hiển thị icon Router Balancing đúng tại các nơi Windows hiển thị entry đó; entry khởi động cùng Windows phải giữ nguyên nhận diện này.
- **FR-005**: Khi đường dẫn cài đặt thay đổi sau cập nhật, entry khởi động cùng Windows phải được đồng bộ lại để trỏ đúng điểm khởi động hiện tại và giữ nhận diện icon.
- **FR-006**: Package release không được chứa mã nguồn frontend, thư mục phát triển, runtime/thư viện không được sử dụng hoặc file sinh ra ngoài danh sách cho phép.
- **FR-007**: Package release phải chứa đầy đủ entry point và runtime cần thiết cho App, Owner, Keeper, updater, sidecar, giao diện và cập nhật; việc loại bỏ file phải qua smoke test thực tế.
- **FR-008**: Quá trình đóng gói phải có guard kiểm tra danh sách file cuối cùng; vi phạm file bị cấm phải làm đóng gói thất bại và nêu đường dẫn vi phạm.
- **FR-009**: Release notes phải ghi dung lượng package, số file/manifest entry, thành phần đã loại bỏ và so sánh với mốc 1.13.6.
- **FR-010**: Thay đổi không được sửa hành vi cân bằng tải, proxy, provider, xác thực, dataset, cập nhật hoặc định dạng dữ liệu hiện có.
- **FR-011**: Mọi thay đổi hành vi khởi động/đóng gói phải có kiểm thử tự động hoặc acceptance evidence tái hiện được trước khi phát hành.

### Key Entities

- **Root entry point (“fast start”)**: đường dẫn ở thư mục gốc package dùng để mở ứng dụng nhanh.
- **Điểm khởi động cùng Windows**: entry được đồng bộ khi ứng dụng chạy hoặc khi người dùng đổi setting; có thể trỏ qua root entry point.
- **Payload bắt buộc**: tập file/thành phần phải có để App, Owner, Keeper, updater, sidecar và giao diện hoạt động.
- **Payload bị cấm**: tập file/thư mục không được xuất hiện trong package release cuối.
- **Bằng chứng kích thước**: số đo dung lượng, số file và so sánh giữa các release.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: 100% lượt mở ứng dụng theo đường khởi động thông thường và khởi động cùng Windows không để cửa sổ terminal hiện diện sau khi ứng dụng sẵn sàng hoặc sau khi đóng ứng dụng.
- **SC-002**: 100% trường hợp khởi động thất bại được kiểm thử vẫn có thông báo hoặc file chẩn đoán đủ để xác định nguyên nhân mà không cần terminal.
- **SC-003**: 100% root entry point (“fast start”), shortcut được cung cấp và entry khởi động cùng Windows hiển thị icon Router Balancing đúng khi được Windows hiển thị.
- **SC-004**: Package release cuối có 0 file/thư mục thuộc danh sách bị cấm và 100% payload bắt buộc hiện diện.
- **SC-005**: Dung lượng package release mới nhỏ hơn mốc 1.13.6 là 311.952.856 byte; mức giảm thật được ghi trong release notes. Mục tiêu tối thiểu ban đầu là 15%; nếu không đạt được vì lý do an toàn, phải có quyết định ghi rõ kèm bằng chứng trước khi phát hành.
- **SC-006**: Smoke test từ package mới đạt: App/Owner/Keeper khởi động, giao diện sẵn sàng và request qua provider giả thành công.
- **SC-007**: Không thay đổi hành vi đã được kiểm chứng của proxy, provider, dataset, cập nhật và dữ liệu người dùng trong phạm vi release này.

## Assumptions

- “Bản 0.13.6” trong yêu cầu là bản đang có phiên bản `1.13.6`; tài liệu này dùng `1.13.6` để khớp artifact hiện tại.
- “Fast start” đã được người dùng xác nhận là root entry point trong thư mục gốc của app, không phải một tính năng riêng và không đồng nhất với setting start-with-Windows; start-with-Windows chỉ được kiểm tra vì entry có thể trỏ qua root launcher.
- Nền tảng ưu tiên cho release này là Windows x64 unpackaged hiện tại; các nền tảng khác không bị regression nhưng không mở rộng phạm vi.
- Icon hiện có của ứng dụng là nguồn nhận diện; chưa tạo bộ nhận diện thương hiệu mới.
- Việc loại bỏ dependency chỉ được thực hiện khi chứng minh không thành phần nào đang dùng; không tinh gọn bằng cách cắt runtime cần thiết.
- Người dùng xác nhận build có **3 DLL OnnxRuntime**; local publish audit trên branch này chưa tái hiện, nên implementation phải truy vết artifact/đường dẫn build thật trước khi loại bỏ.
- Release này không xử lý các hạng mục observability, UI/Core separation, CLI/headless mode, provider, proxy, security hoặc nâng .NET 11; đó là các release kế tiếp theo lộ trình đã duyệt.