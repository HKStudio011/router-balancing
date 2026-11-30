# Feature Specification: Giữ kết nối request qua cập nhật theo generation

**Feature Branch**: `feat/keeper-generational-update`

**Created**: 2026-11-26

**Status**: Verification review — production vertical slice và packaged handoff smoke đã pass; chờ independent review cuối

**Input**: User description: "Cải thiện update để request đang trong hàng đợi và request mới không bị mất kết nối khi app hoặc Connection Keeper thay phiên bản. Một bộ phận ổn định giữ kết nối client; request mới được chuyển sang generation mới ở trạng thái chờ. Generation cũ phải xử lý hết hàng đợi và danh sách thực thi trước khi generation mới được dispatch. Hỗ trợ cả streaming và non-streaming; timeout của client không thuộc trách nhiệm của app."

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Request hiện hữu được phục vụ trọn vẹn qua cập nhật (Priority: P1)

Client có request streaming hoặc non-streaming đang chờ hoặc đang được phục vụ khi app hay Connection Keeper cập nhật. Client vẫn giữ cùng kết nối và nhận kết quả cuối cùng mà không phải gửi lại request do phía server chủ động cắt kết nối.

**Why this priority**: Đây là giá trị cốt lõi của feature. Cắt kết nối hiện khiến client retry trong khi request cũ vẫn có thể được khôi phục và chạy ngầm, gây lãng phí quota và nguy cơ gọi upstream trùng.

**Independent Test**: Cho một generation hiện hữu phục vụ đồng thời request đang chạy và request trong hàng đợi ở cả hai chế độ streaming/non-streaming, thực hiện cập nhật có kế hoạch rồi kiểm tra toàn bộ kết nối và kết quả cuối cùng mà không dựa vào client retry.

**Acceptance Scenarios**:

1. **Given** request đang được generation cũ phục vụ, **When** quá trình cập nhật bắt đầu, **Then** request đó được phép hoàn tất và kết quả được trả trên chính kết nối ban đầu.
2. **Given** request còn trong hàng đợi của generation cũ, **When** generation mới đã sẵn sàng nhận request mới, **Then** generation cũ vẫn tiếp tục phục vụ request đã nhận cho đến khi hàng đợi và danh sách thực thi của nó đều rỗng.
3. **Given** một request streaming đang chờ qua cập nhật, **When** chưa có nội dung kết quả, **Then** client vẫn nhận tín hiệu giữ kết nối theo hành vi hiện có và sau đó nhận đúng kết quả của request.
4. **Given** một request non-streaming đang chờ qua cập nhật, **When** chưa có kết quả thực, **Then** hệ thống không trả một response thành công giả và chỉ hoàn tất response khi có kết quả hoặc lỗi thực.

5. **Given** execution list của generation cũ đã về 0 nhưng một response vẫn chưa finalize, **When** hệ thống đánh giá drain, **Then** generation cũ chưa được seal và generation mới chưa được nhận quyền dispatch.

---

### User Story 2 - Request mới được nhận an toàn trong thời gian chuyển generation (Priority: P1)

Trong lúc generation cũ đang xử lý nốt request của mình, client vẫn có thể gửi request mới. Những request này được gán cho generation mới, giữ kết nối và xếp hàng chờ nhưng chưa được thực thi cho tới khi generation cũ hoàn tất toàn bộ công việc.

**Why this priority**: Nếu chỉ bảo vệ request cũ nhưng từ chối hoặc làm mất request mới, trải nghiệm cập nhật vẫn bị gián đoạn và client vẫn phải retry.

**Independent Test**: Bắt đầu chuyển generation khi generation cũ vẫn còn công việc, gửi nhiều request mới ở cả hai chế độ, xác nhận chúng chỉ thuộc generation mới, chưa phát sinh execution khi đang chờ và được phục vụ sau rào chắn chuyển generation.

**Acceptance Scenarios**:

1. **Given** generation mới đang ở trạng thái chờ và generation cũ còn request, **When** client gửi request mới, **Then** request được gán duy nhất cho generation mới và được đưa vào hàng đợi của generation đó.
2. **Given** generation cũ còn request trong hàng đợi hoặc đang thực thi, **When** generation mới đã có request chờ, **Then** generation mới không được dispatch bất kỳ request nào.
3. **Given** hàng đợi và danh sách thực thi của generation cũ đều đã rỗng và generation mới sẵn sàng, **When** chuyển quyền dispatch, **Then** generation mới bắt đầu phục vụ request chờ và generation cũ không tạo thêm execution.
4. **Given** request mới có mức ưu tiên cao hơn request còn sót trong generation cũ, **When** đang trong thời gian chuyển generation, **Then** quy tắc generation cũ trước vẫn được áp dụng trước khi xét ưu tiên trong generation mới.

5. **Given** quá trình chuyển generation đang diễn ra, **When** operator xem trạng thái hệ thống, **Then** họ thấy generation nào đang giữ quyền dispatch và số request chờ/đang thực thi của từng generation.

6. **Given** một handoff đang diễn ra, **When** một update khác được yêu cầu, **Then** update đó bị từ chối hoặc xếp hàng và không tạo generation thứ ba đồng thời.
7. **Given** Holding queue đã đạt giới hạn, **When** có thêm request mới, **Then** request đó nhận lỗi retryable trước khi được chấp nhận và generation mới vẫn không được dispatch sớm.

---

### User Story 3 - Request đang chờ vẫn kiểm soát được (Priority: P2)

Người dùng hoặc client vẫn có thể hủy và thay đổi mức ưu tiên của request đang chờ trong generation mới. Các thay đổi được giữ đúng khi generation đó được phép dispatch.

**Why this priority**: Giữ request trong thời gian dài mà không cho hủy hoặc đổi ưu tiên sẽ làm mất khả năng kiểm soát hiện có và có thể khiến hệ thống thực thi request mà client không còn muốn.

**Independent Test**: Đưa generation mới vào trạng thái chờ với nhiều request, hủy một request và thay đổi ưu tiên các request còn lại, sau đó mở dispatch và kiểm tra request bị hủy không được thực thi còn thứ tự thực thi đúng trạng thái ưu tiên cuối cùng.

**Acceptance Scenarios**:

1. **Given** request đang chờ trong generation mới, **When** request bị hủy trước khi dispatch, **Then** request không được gửi tới upstream và kết quả hủy được trả về đúng kết nối.
2. **Given** nhiều request đang chờ trong cùng generation, **When** mức ưu tiên thay đổi trước lúc mở dispatch, **Then** thứ tự phục vụ tuân theo mức ưu tiên cuối cùng và quy tắc FIFO trong cùng mức.
3. **Given** generation mới đang chờ, **When** client ngắt kết nối hoặc hết timeout, **Then** hệ thống áp dụng hành vi hủy hiện có và không coi đây là lỗi giữ kết nối của cập nhật.
4. **Given** quá trình chuyển generation đang diễn ra, **When** một caller không được ủy quyền cố gắng nộp request nội bộ hoặc thay đổi trạng thái generation, **Then** hành động bị từ chối và trạng thái request/generation không thay đổi.

---

### Edge Cases

- **Generation mới không đạt kiểm tra sẵn sàng trước khi nhận request:** hủy chuyển generation, generation cũ tiếp tục bình thường và không có request nào bị chuyển sang.
- **Generation mới gặp controlled failure sau khi đã nhận request nhưng trước khi được dispatch:** chỉ request có bằng chứng `everDispatched = false` mới được chuyển lại; request có trạng thái không xác định phải bị quarantine thay vì replay.
- **Generation cũ không thể drain:** generation mới tiếp tục giữ request ở trạng thái chờ, hệ thống không ép chuyển quyền dispatch và không cho hai generation vượt giới hạn concurrency chung.
- **Generation cũ crash khi còn dispatched/unknown work:** không tự replay request và không kích hoạt generation mới chỉ vì generation cũ ngừng message; handoff chuyển sang trạng thái cần recovery bảo thủ.
- **Holding queue đạt giới hạn:** request vượt giới hạn nhận lỗi retryable trước khi được chấp nhận; các connection/request đã nhận không bị đóng và generation mới vẫn không được dispatch sớm.
- **Cập nhật bị hủy giữa chừng:** generation cũ được khôi phục trạng thái phục vụ nếu vẫn còn sống; request đã chuyển sang generation mới nhưng chưa dispatch phải được giữ hoặc chuyển lại an toàn, không mất và không chạy trùng.
- **Message từ generation cũ đến trễ:** hệ thống nhận diện generation phát sinh message và không áp kết quả/cancel của generation cũ lên request hoặc trạng thái của generation mới.
- **Hai phiên bản không tương thích giao thức bàn giao:** dừng cập nhật trước khi chuyển request mới sang generation mới.
- **Client tự ngắt hoặc timeout:** xử lý như hủy phía client; không tự retry hoặc replay request nhằm bù kết nối đã mất.
- **Bộ giữ kết nối ổn định hoặc máy chủ gặp sự cố:** không thuộc bảo đảm giữ kết nối của feature này.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Hệ thống MUST giữ kết nối client của request streaming và non-streaming trong suốt quá trình cập nhật app hoặc Connection Keeper có kế hoạch, trừ khi client tự hủy/ngắt.
- **FR-002**: Hệ thống MUST cho phép mọi request đang thực thi trong generation cũ hoàn tất trước khi generation đó ngừng phục vụ.
- **FR-003**: Hệ thống MUST tiếp tục dispatch các request đã nằm trong hàng đợi của generation cũ cho tới khi hàng đợi này rỗng; không đóng băng rồi khôi phục chúng sau restart như luồng cập nhật cũ.
- **FR-004**: Generation mới MUST đạt kiểm tra sẵn sàng và tương thích trước khi nhận request mới, và phải được kiểm tra lại tại commit chuyển quyền dispatch.
- **FR-005**: Sau khi chuyển luồng request mới, hệ thống MUST gán mỗi request mới cho đúng một generation và duy trì liên kết đó cho tới khi request kết thúc hoặc được chuyển lại an toàn khi còn chờ.
- **FR-006**: Generation mới MUST nhận và xếp hàng request mới nhưng không được dispatch, reserve execution slot hoặc tạo upstream side effect khi generation cũ còn công việc chưa hoàn tất.
- **FR-007**: Hệ thống MUST chỉ chuyển quyền dispatch và kết thúc generation cũ sau khi generation đó đã được seal ở trạng thái quiescent: không còn request chờ, execution, dispatch preparation, retry/requeue hoặc response chưa được finalize; generation mới cũng phải sẵn sàng nhận quyền dispatch.
- **FR-008**: Tại mọi thời điểm, hệ thống MUST có tối đa một generation được phép tạo execution mới.
- **FR-009**: Trong mỗi generation, hệ thống MUST giữ quy tắc hàng đợi ưu tiên hiện có, FIFO trong cùng mức và cho phép hủy/đổi ưu tiên request trước khi dispatch.
- **FR-010**: Hệ thống MUST áp dụng rào chắn “generation cũ trước, generation mới sau”; ưu tiên của request trong generation mới không được vượt rào chắn này.
- **FR-011**: Request streaming đang chờ MUST tiếp tục nhận tín hiệu giữ kết nối; request non-streaming MUST được giữ chờ mà không nhận response thành công giả.
- **FR-012**: Mỗi request và message liên quan MUST được nhận diện bằng request ID, generation và ownership revision; handoff message còn phải khớp handoff hiện tại để message trễ không thể đổi trạng thái hoặc ghép nhầm response.
- **FR-013**: Hệ thống MUST theo dõi `everDispatched` bất biến cho mỗi request và MUST NOT replay request đã từng dispatch, kể cả request đã quay lại queue do park/requeue. Chỉ request được xác nhận `everDispatched = false`, còn Pending và thuộc source generation đã bị fence mới được chuyển generation khi rollback.
- **FR-014**: Khi generation mới gặp controlled failure trước lúc nhận quyền dispatch và trạng thái request còn xác định được, hệ thống MUST giữ request không mất, không chạy trùng và cho phép generation cũ tiếp tục hoặc tiếp nhận lại request còn chờ. Nếu không chứng minh được request chưa dispatch, hệ thống phải quarantine thay vì replay.
- **FR-015**: Cơ chế chuyển generation MUST NOT làm tổng execution vượt giới hạn concurrency của provider/account; không được nhân đôi giới hạn do hai generation cùng dispatch.
- **FR-016**: Hệ thống MUST ghi nhận trạng thái chuyển generation và số request chờ/đang thực thi của từng generation đủ để kiểm chứng rào chắn chuyển quyền và chẩn đoán request bị kẹt.
- **FR-017**: Ngoài thời gian cập nhật, hành vi request, xác thực, hủy, ưu tiên, retry/failover và response hiện có MUST được giữ nguyên.
- **FR-018**: Chỉ các thành phần được ủy quyền của hệ thống mới được nộp request nội bộ, chuyển trạng thái generation hoặc điều khiển request; cập nhật MUST NOT mở thêm đường bỏ qua xác thực client hiện có.
- **FR-019**: Hệ thống MUST chỉ cho phép một handoff đang diễn ra và tối đa hai serving generation chưa retire; update tiếp theo phải bị từ chối hoặc xếp hàng cho tới khi handoff hiện tại kết thúc.
- **FR-020**: Khi rollback hợp nhất request Pending trở lại một queue, hệ thống MUST giữ admission order ban đầu và áp dụng lại quy tắc ưu tiên hiện hành; cancel/priority trước transfer phải đi cùng request.
- **FR-021**: Hàng đợi của generation Holding MUST có giới hạn tài nguyên hữu hạn. Khi đạt giới hạn, hệ thống phải từ chối request mới trước khi chấp nhận bằng lỗi retryable, không làm rớt các request đã nhận và không mở dispatch sớm để giải phóng queue.

### Key Entities *(include if feature involves data)*

- **Client Request**: Một yêu cầu logic từ client, gồm request ID, chế độ streaming/non-streaming, nội dung cần thiết, mức ưu tiên, generation sở hữu, ownership revision, trạng thái lifecycle và cờ `everDispatched` bất biến.
- **Client Connection**: Kết nối nhận response của request, được duy trì độc lập với việc thay generation phục vụ trong một cập nhật có kế hoạch.
- **Serving Generation**: Một thế hệ app/Keeper phục vụ request, có phiên bản, trạng thái `Active`, `Holding`, `Draining`, `Sealed` hoặc `Retired`, cùng số request chờ, đang thực thi và response chưa finalize.
- **Generation Handoff**: Phiên chuyển quyền phục vụ giữa hai generation, gồm trạng thái sẵn sàng, thời điểm chuyển request mới, drain certificate và kết quả thành công/hủy/lỗi.

- **Controlled Failure**: Lỗi được quan sát qua control/readiness path trong khi authoritative request state vẫn khả dụng, cho phép withdraw/fence xác định. Process crash, mất message hoặc mất ownership state không được mặc định là controlled failure; trường hợp không chứng minh được request chưa dispatch phải đi quarantine/recovery bảo thủ.

### Scope Boundaries

- Bảo đảm giữ kết nối áp dụng cho cập nhật app và Connection Keeper có kế hoạch trên Windows desktop.
- Không đặt mục tiêu cập nhật chính bộ giữ kết nối ổn định mà vẫn giữ mọi kết nối; trường hợp này cần một cơ chế handoff riêng ở cấp thấp hơn.
- Lần nâng cấp đầu tiên từ kiến trúc legacy chưa có bộ giữ kết nối độc lập là migration ngoài bảo đảm zero-disconnect; bảo đảm bắt đầu với các cập nhật thực hiện sau khi bộ giữ kết nối đã sở hữu public connections.
- Update cần thay đổi shared schema/state theo cách không tương thích ngược giữa hai generation phải dùng maintenance flow riêng; zero-disconnect handoff chỉ áp dụng khi cả hai generation tương thích với state đang dùng.
- Sau activation commit, lỗi generation mới không kích hoạt automatic rollback để replay request về generation cũ; recovery phải đi tiếp bằng generation active hoặc một forward handoff mới.
- Không mở rộng bảo đảm cho process crash, mất điện, reboot hoặc lỗi bộ giữ kết nối.
- Không bảo đảm vượt qua timeout hoặc chính sách hủy của client.
- Không thay đổi retry/failover hợp lệ của engine; tiêu chí chống trùng chỉ nhắm vào execution phát sinh thêm do cập nhật/chuyển generation.
- Không duy trì thứ tự ưu tiên toàn cục giữa hai generation trong thời gian handoff; generation cũ luôn được xử lý hết trước.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: Trong ma trận kiểm thử cập nhật app và Connection Keeper có request streaming/non-streaming ở trạng thái chờ, đang chạy và mới gửi, **100%** kết nối không bị server đóng do cập nhật và nhận được terminal outcome tương ứng.
- **SC-002**: Ma trận kiểm thử ghi nhận **0 execution bổ sung do cập nhật hoặc handoff**; mọi upstream attempt đều thuộc một request đã được dispatch đúng một lần hoặc retry/failover hợp lệ của request đó.
- **SC-003**: **100%** execution của generation mới bắt đầu sau drain certificate xác nhận generation cũ đã quiescent (queue, execution, scheduler activity và response finalization đều đã xong); không có lúc hai generation cùng tạo execution mới.
- **SC-004**: **100%** request mới trong khoảng handoff được gán đúng một generation, có thể hủy/đổi ưu tiên trước dispatch và được phục vụ theo thứ tự ưu tiên hiện hành trong generation của mình.
- **SC-005**: Trong các kịch bản controlled failure hoặc cập nhật bị hủy trước activation commit khi request state còn xác định được, **100%** request đủ điều kiện được giữ hoặc chuyển lại an toàn với **0 request mất và 0 request chạy trùng**; unknown-state request được quarantine thay vì replay.
- **SC-006**: Toàn bộ acceptance scenarios cho request không cập nhật giữ nguyên kết quả so với hành vi trước feature, bao gồm xác thực, hủy, ưu tiên, streaming và non-streaming.

## Assumptions

- Bộ giữ kết nối ổn định có thể duy trì request và response của client trong khi các generation phục vụ được thay thế.
- Generation cũ vẫn đủ khả năng hoàn tất request đã nhận; hệ thống không ép timeout mới chỉ để rút generation nhanh hơn.
- Generation mới và cũ có thể trao đổi thông tin sẵn sàng và trạng thái handoff; nếu không xác nhận được tương thích thì cập nhật dừng trước khi chuyển request mới.
- Các request đang chờ vẫn tuân theo giới hạn kích thước, xác thực và chính sách hủy hiện có.
- Client có trách nhiệm cấu hình timeout phù hợp với khoảng request có thể nằm trong hàng đợi.
