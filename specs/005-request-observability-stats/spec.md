# Feature Specification: Request Observability và Statistics

**Feature Branch**: `005-request-observability-stats`  
**Created**: 2026-12-25  
**Status**: Approved - nguoi dung phe duyet 2026-12-30; 3 open questions da chot (ResolvedModelKey moi, account snapshot theo ten, API Monitor mapping tu audit truth table)

**Input**: Người dùng muốn lịch sử/request info có thêm model; trạng thái chờ slot phải là “đang chờ” chứ không phải “đang thực thi”; Live Request Trace phải hiện model phía sau combo thay vì chỉ tên combo; thống kê phải tính model thật và account khi request đi qua combo; trạng thái cancel phải phân biệt do client hủy hay nguyên nhân khác; cần kiểm tra “headers sent” và “Highest/High” có thực sự tồn tại không; API Monitor đang thiếu trạng thái so với Live Request Trace.

## User Scenarios & Testing *(mandatory)*

### User Story 1 — Request info nói đúng model đã đi đến (P1)

Khi mở request detail/lịch sử, người dùng thấy model yêu cầu ban đầu và model thật đã được dispatch, kể cả khi đi qua combo lồng nhau.

**Independent Test**: Gửi request qua combo một cấp và combo lồng nhau; mở request info; kiểm tra tên combo, đường đi và model thật.

**Acceptance Scenarios**:

1. **Given** request đi qua combo, **When** xem request info, **Then** hiển thị tên combo và model/provider/account thật đã được chọn.
2. **Given** model alias/pin được resolve, **When** xem lịch sử, **Then** model thật không bị ghi đè bởi alias.
3. **Given** request failover sang candidate khác, **When** xem attempt/lịch sử, **Then** model thật của attempt cuối hoặc toàn bộ attempt hiện có được truy vết nhất quán.

### User Story 2 — Trạng thái thực thi đúng (P1)

Request đang chờ slot phải được hiển thị là chờ, không phải đang thực thi. “Headers sent”, “Highest/High” và các badge khác chỉ hiển thị khi có dữ liệu thật từ pipeline.

**Independent Test**: Tạo request park do hết slot; quan sát Live Trace và API Monitor; kiểm tra trạng thái và các badge.

**Acceptance Scenarios**:

1. **Given** request đã dispatch nhưng bị park chờ slot, **When** xem trace, **Then** trạng thái là “chờ slot/waiting”, không phải “đang thực thi”.
2. **Given** response chưa commit headers, **When** xem trace, **Then** không hiển thị “headers sent”.
3. **Given** request có priority Normal/High/Highest thật, **When** xem trace, **Then** badge khớp priority đang được queue sử dụng.
4. **Given** một trạng thái không còn được pipeline phát, **When** audit UI, **Then** trạng thái đó được xóa hoặc map về trạng thái thật, không giữ nhãn ảo.

### User Story 3 — API Monitor và Live Trace dùng chung ngôn ngữ trạng thái (P1)

API Monitor không được thiếu trạng thái quan trọng mà Live Request Trace đang có, và hai màn hình không được diễn giải cùng một event thành hai nghĩa khác nhau.

**Independent Test**: Chạy các kịch bản received, dispatch, attempt, park, headers sent, finished, canceled và so sánh hai màn hình.

**Acceptance Scenarios**:

1. **Given** cùng một lifecycle event, **When** xem cả hai màn hình, **Then** trạng thái và ý nghĩa không mâu thuẫn.
2. **Given** request bị client ngắt, **When** xem API Monitor, **Then** trạng thái phân biệt được với cancel từ UI/API.
3. **Given** record đã bị ring evict, **When** mở detail, **Then** thông tin hiển thị không sai thành “đang chạy”.

### User Story 4 — Thống kê theo model thật và account (P1)

Thống kê phải tính model phía sau combo và account đã dùng, thay vì chỉ tính combo; request đi tới phải được tính vào model/provider/account thật.

**Independent Test**: Gửi nhiều request qua cùng combo nhưng 다른 model/account; kiểm tra breakdown stats và usage.

**Acceptance Scenarios**:

1. **Given** combo có nhiều model, **When** request được dispatch đến model X, **Then** thống kê có dòng model X và model thật đó được tính request/token.
2. **Given** failover sang account B, **When** thống kê, **Then** account B được tính đúng với attempt thực tế.
3. **Given** dữ liệu lịch sử trước release, **When** xem thống kê, **Then** không suy diễn sai model/account nếu thiếu snapshot; hiển thị “không rõ” thay vì gán bừa.

### User Story 5 —Cancel reason rõ (P2)

Request info phải phân biệt client ngắt kết nối, người dùng bấm hủy, hệ thống hủy do shutdown/update và lỗi upstream.

**Independent Test**: Kích hoạt từng nguyên nhân kết thúc; kiểm tra nhãn và log.

**Acceptance Scenarios**:

1. **Given** client ngắt kết nối, **When** xem request info, **Then** ghi “client đã hủy/ngắt” thay vì “đã hủy” chung chung.
2. **Given** người dùng bấm hủy trong UI, **When** xem request info, **Then** ghi rõ nguồn hủy là người dùng/API.
3. **Given** shutdown/update hủy request, **When** xem request info, **Then** phân biệt với cancel từ client.

### Edge Cases

- Combo lồng nhau nhiều cấp; model thật chỉ rõ ở lá cuối.
- Attempt retry đổi model/account; thống kê không đếm trùng một request thành nhiều request.
- Ring 50 record của API Monitor evict trước khi terminal; detail phải dùng nguồn còn khả dụng.
- Dữ liệu cũ không có model/account snapshot.
- Priority update giữa lúc trace đang render.
- Client disconnect khi response đã bắt đầu stream.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Request info/lịch sử phải hiển thị model thật đã dispatch, phân biệt với model alias/yêu cầu ban đầu.
- **FR-002**: Khi đi qua combo, hiển thị combo và model thật phía sau; combo lồng nhau phải có đường đi đủ rõ.
- **FR-003**: Trạng thái chờ slot phải là waiting/parked, không được hiển thị là đang thực thi.
- **FR-004**: “Headers sent” chỉ được hiển thị khi pipeline thực sự ghi nhận headers đã commit.
- **FR-005**: Badge priority chỉ phản ánh priority thật đang được queue sử dụng.
- **FR-006**: API Monitor và Live Request Trace phải dùng mapping trạng thái nhất quán từ cùng nguồn event.
- **FR-007**: Stats phải có chiều model thật và account cho request đi qua combo/failover.
- **FR-008**: Một request chỉ được tính một lần vào request count tổng, nhưng có thể truy vết các attempt/model/account.
- **FR-009**: Cancel phải phân biệt client disconnect, user/API cancel, system cancel và upstream failure.
- **FR-010**: Dữ liệu lịch sử thiếu snapshot không được gán suy diễn; phải hiển thị trạng thái không rõ.
- **FR-011**: Không làm lộ prompt/response/secret trong trace/stats mới.

### Key Entities

- **Request Identity**: request id, model yêu cầu ban đầu, model thật, combo path.
- **Execution Attempt**: provider, account, model, status, failure kind.
- **Lifecycle State**: received, dispatching, waiting slot, attempting, headers sent, finished, canceled.
- **Cancel Source**: client, user/API, system, upstream.
- **Stats Dimensions**: model thật, provider, account, combo, ngày, outcome.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: 100% request đi qua combo hiển thị model thật trong request info.
- **SC-002**: 0 request chờ slot bị hiển thị là đang thực thi trong test lifecycle.
- **SC-003**: 100% badge headers/priority có bằng chứng event tương ứng hoặc không hiển thị.
- **SC-004**: API Monitor không còn trạng thái mồ côi so với Live Trace trong ma trận lifecycle đã kiểm tra.
- **SC-005**: Stats có breakdown model thật và account; request count không bị nhân đôi khi failover.
- **SC-006**: Cancel reason đúng trong 100% kịch bản test: client, user/API, system, upstream.

## Assumptions

- “Model phía sau combo” là model thật ở lá cuối cùng đã được dispatcher chọn, không phải toàn bộ danh sách member.
- Stats request count vẫn tính theo request, không tính theo attempt; attempt/model/account là chiều truy vết.
- Dữ liệu lịch sử không bắt buộc backfill nếu không thể khôi phục snapshot đã ghi.
- Release này không đổi hành vi routing/failover; chỉ observability và statistics.
