# Special Specification: Hotfix NVIDIA và Request Info

**Feature Branch**: chưa tạo — làm việc trên workspace hiện tại, không tách worktree.

**Created**: 2026-12-26

**Status**: Đã triển khai bản sửa rà soát; đang convergence. 85 test nhóm liên quan pass; full suite 2.231 pass / 3 fail ngoài phạm vi hotfix. Chưa cài đặt app.

**Input**: Người dùng yêu cầu phân tích request NVIDIA qua OpenCode/Hermes, thử chẩn đoán lỗi, rút gọn số token và sửa Prompt/Response trong Request Info. Sau đó yêu cầu tạo spec riêng cho phiên hotfix này.

**Base revision khi ghi nhận**: `a33b8bc` (các thay đổi hotfix chưa commit trong workspace).

## 1. Bối cảnh và trạng thái thực tế

Phiên hotfix này đã được thực hiện trực tiếp trước khi có spec riêng. Tài liệu này tập hợp phạm vi đã thống nhất, bằng chứng hiện có và các hạng mục còn thiếu; không che giấu việc implementation đi trước specification.

| Hạng mục | Trạng thái tại thời điểm ghi spec |
|---|---|
| Đối chiếu OpenCode/Hermes gọi trực tiếp NVIDIA và qua app | Đã khảo sát source client đang cài và cấu hình; chưa có raw payload của các request thất bại cũ |
| Chẩn đoán lỗi NVIDIA | Đã có thay đổi source, chỉ ghi metadata khi NVIDIA trả lỗi; chưa cài đè app đang chạy |
| Token `k/M/B` | Đã có thay đổi source cho cột Tokens, token trong popup và Σ Token; chưa kiểm tra trực quan trên ứng dụng đang chạy |
| Prompt/Response Request Info | Đã xác định thiếu đường chuyển dữ liệu từ Keeper sang UI bằng khảo sát source; chưa sửa |
| Kiểm thử toàn bộ | Chưa xanh: lần full suite gần nhất có 4 lỗi; chạy lại 3 lỗi trong đó đã pass, test publish thuộc thay đổi khác vẫn fail |

Không được suy ra rằng bản cài đặt `1.13.6+da59efe` đã chứa các thay đổi trên chỉ vì source đã sửa.

## 2. Mục tiêu và ngoài phạm vi

### Mục tiêu

1. Có đủ bằng chứng an toàn để phân biệt lỗi tham số, lỗi kiểm tra media và lỗi nội dung khi gọi NVIDIA.
2. Hiển thị token dễ đọc mà không làm mất độ chính xác của số liệu.
3. Request mới trong Request Info của UI hiển thị được Prompt/Response mà backend thực sự đã lưu.
4. Phân biệt rõ dữ liệu chưa được thu thập, đã thu thập nhưng đang chờ đồng bộ và đã hết giới hạn lưu trữ.

### Ngoài phạm vi hotfix

- Đổi provider/model mặc định, nâng cấp OpenCode/Hermes hoặc sửa source các client bên ngoài.
- Tự động hạ reasoning effort, đổi sang `max`/`high`, vô hiệu hóa safety filter hoặc retry để vượt kiểm tra nội dung.
- Tự động gửi lại prompt, ảnh hoặc nội dung hội thoại để sao chép vào log.
- Thêm database lưu lịch sử prompt/response hoặc tăng dung lượng mặc định.
- Khôi phục nội dung request cũ đã bị evict khỏi bộ nhớ.
- sửa release workflow, startup/package hygiene hoặc các thay đổi song song của phiên khác.

## 3. User stories và acceptance scenarios

### US1 — Chẩn đoán lỗi NVIDIA (P1)

Là người vận hành app, tôi cần biết tại sao một request NVIDIA thất bại mà không phải đọc toàn bộ hội thoại trong Log.

**Independent test**: gửi request lỗi qua pipeline dùng stub upstream, kiểm tra LogEntry và phản hồi trả về.

**Acceptance scenarios**

1. **Given** provider NVIDIA trả 422, 400 hoặc 503, **when** request kết thúc bằng lỗi, **then** Log có cảnh báo gắn đúng Request ID/ClientKeyId, status, thông báo lỗi đã được phép ghi và request ID upstream nếu có.
2. **Given** body chứa prompt, ảnh, API key hoặc tool output, **when** diagnostic được ghi, **then** bản ghi không chứa các nội dung đó; metadata chỉ gồm các trường được chọn.
3. **Given** upstream trả lỗi và app đã đổi model/normalize tool message, **when** diagnostic được ghi, **then** metadata không gọi body trước normalization là body cuối cùng đã gửi.
4. **Given** Log hoặc DB lỗi, **when** diagnostic không ghi được, **then** status, body, retry policy và outcome của request không đổi.
5. **Given** provider không phải NVIDIA hoặc request thành công, **when** hoàn tất xử lý, **then** không phát sinh diagnostic NVIDIA riêng.

### US2 — Số token dễ đọc (P2)

Là người dùng API Monitor, tôi muốn thấy token lớn rút gọn nhưng vẫn biết số liệu là token, không phải thời gian.

**Independent test**: kiểm tra formatter và kết quả render của bảng/popup bằng dữ liệu cố định.

**Acceptance scenarios**

1. **Given** 999 token, **when** hiển thị, **then** vẫn là `999`.
2. **Given** 1.234 token, **when** hiển thị, **then** là `1.2k` theo quy định làm tròn hiện có.
3. **Given** 1.500.000 hoặc 1.200.000.000 token, **when** hiển thị, **then** tương ứng `1.5M` và `1.2B`.
4. **Given** Σ Token lớn, **when** hiển thị, **then** giá trị rút gọn không làm thay đổi tổng trong store; tooltip giữ số đầy đủ.
5. **Given** upstream không trả usage, **when** hiển thị, **then** vẫn là `—`, không biến thành `0`.
6. **Given** TTFT, **when** hiển thị, **then** vẫn là `ms`/`s`; không áp hậu tố token cho thời gian.

### US3 — Prompt/Response của Request Info (P1)

Là người dùng app generational, tôi muốn xem nội dung request mới ngay trong cùng popup, không phải suy ra từ trace.

**Independent test**: chạy request qua ranh giới Keeper → event relay → UI; không dùng chung một store cho cả producer và consumer để tự kiểm chứng.

**Acceptance scenarios**

1. **Given** một Keeper đang phục vụ UI, **when** request thành công và nội dung đã được store backend lưu, **then** popup UI có Prompt và Response tương ứng request đó.
2. **Given** request đang chạy hoặc response chưa đồng bộ, **when** mở popup, **then** hiển thị trạng thái chờ phù hợp, không báo dữ liệu đã bị mất.
3. **Given** request lỗi, **when** mở popup, **then** không hiển thị Response thành công giả; nội dung lỗi hiện có phải được phân biệt rõ với Prompt/Response.
4. **Given** body vượt giới hạn hiện có, **when** đồng bộ, **then** áp đúng giới hạn byte và đánh dấu cắt; không âm thầm coi bản cắt là full body.
5. **Given** kết nối Keeper mất hoặc generation thay đổi, **when** UI nhận lại sự kiện, **then** không ghép body của generation/request khác hoặc nhân đôi tổng token.
6. **Given** nhiều request, **when** đồng bộ, **then** giới hạn ring và tổng token hôm nay của UI không tăng không kiểm soát; không ghi thêm prompt vào log/chrome profile.

## 4. Yêu cầu chức năng

### NVIDIA

- **FR-001**: Hệ thống phải giữ nguyên hành vi forward, response và retry khi ghi diagnostic.
- **FR-002**: Diagnostic phải bounded và chỉ chứa allowlist metadata; không tin rằng redactor chung đủ để cho phép lưu mọi free-text có thể sao chép prompt.
- **FR-003**: Thông tin mô tả shape phải phản ánh đúng ranh giới xử lý: body client, body đã chuẩn hóa của app, body đã đi qua profile NVIDIA nếu có.
- **FR-004**: Metadata phải đi qua cùng pipeline ghi log thật; test không được chỉ dùng capturing log bỏ qua redaction.
- **FR-005**: Không tự động sửa reasoning effort hoặc nội dung ảnh chỉ vì nhận HTTP 422/400/503.
- **FR-006**: Việc đồng bộ Prompt/Response cho Request Info phải được kiểm chứng qua ranh giới tiến trình; không giả định store UI và store Keeper là một instance.

### Token và Request Info

- **FR-007**: Dùng lại formatter token hiện có; không thêm dependency hay định dạng riêng cho từng ô.
- **FR-008**: Giữ dữ liệu số đầy đủ trong store; rút gọn chỉ là tầng hiển thị.
- **FR-009**: Request Info phải phân biệt `chưa có`, `đang chờ`, `có nội dung`, `đã cắt` và `hết giới hạn lưu`; không dùng một dấu `—` cho mọi trường hợp.
- **FR-010**: Đồng bộ không được vượt quyền truy cập, không gửi body tới client khác và không tăng mặt phẳng lưu dữ liệu ngoài phạm vi hotfix.

## 5. Bằng chứng NVIDIA đã quan sát

Các phép thử dùng nội dung vô hại và cùng một account NVIDIA; đây là quan sát tại một thời điểm, không phải hợp đồng bất biến của API.

| Nội dung thử | Kết quả |
|---|---|
| Văn bản thông thường, thinking tắt, effort low/high/ultra | HTTP 200 |
| Effort medium/max | HTTP 400 `Invalid request` |
| Effort giá trị không hợp lệ để đối chứng | HTTP 400, thông báo liệt kê các mức được chấp nhận |
| PNG trắng có chữ HELLO | HTTP 503 `content safety screening is temporarily unavailable` |
| Tool result có/không có `name` trong request nhỏ | HTTP 200 |

Request `93eac4a3` và `945409e4` trong log app là 422 với model `qwen/qwen4-35b-a3b`. Log app chỉ lưu status, không lưu body lỗi; chưa xác định được nguyên nhân của hai request này.

Log Hermes có các lần nhận 422 safety khi tạo title và 503 safety khi phân tích ảnh; các sự việc này không được gộp thành một nguyên nhân. Chưa tìm thấy bằng chứng nguyên nhân cụ thể của lỗi `ultra → max` do người dùng báo.

## 6. Nguyên nhân Prompt/Response được xác định bằng source

Đường generational hiện tại:

1. `router-balancing/MauiProgram.cs` đăng ký `ITraceFeed` và `IApiMonitorStore` trong tiến trình UI; `SocketOwnerProxyHost` gửi request qua Socket Owner/Keeper.
2. Keeper chạy tiến trình riêng và có DI container riêng; `ProxyApp` tạo monitor trong Keeper khi chưa có instance.
3. `KeeperRequestService` gọi `ProxyApp.RunQueueFirstAsync`; prompt/response được ghi vào monitor của Keeper.
4. `KeeperControlService` chuyển sự kiện trace/log. `TraceEvent` không chứa prompt/response.
5. `OwnerEventRelay` đưa trace/log sang UI; UI monitor dựng record từ trace với `promptBody: null`.
6. Popup có record nhưng `PromptBody`/`ResponseBody` null nên hiển thị `—` cho mọi request.

**Lưu ý kiểm chứng**: đây là kết luận đối chiếu source, chưa phải bản ghi runtime của nội dung trong Keeper. Cần test tích hợp xác nhận cả đường đồng bộ sau khi sửa.

## 7. Hướng thiết kế đang thực hiện

Đã thống nhất với người dùng hướng đồng bộ dữ liệu monitor cần thiết từ Keeper sang UI, có giới hạn và kiểm thử đúng ranh giới.

- Ưu tiên cơ chế sự kiện/cursor sẵn có thay vì thêm một API kéo dữ liệu riêng hoặc chuyển toàn bộ pipeline vào UI.
- Chỉ chuyển dữ liệu của generation hiện tại và request thuộc phạm vi quan sát; giữ giới hạn ring/body hiện có.
- Tránh lưu bản sao prompt vào log hoặc thêm bảng database trong hotfix.
- Cần chốt hợp đồng cụ thể trong plan: những trường nào được đồng bộ, xác định generation/request bằng khóa nào, xử lý mất kết nối và replay thế nào.
- Việc chọn codec/diagram không phải là yêu cầu người dùng phải quyết định; agent chịu trách nhiệm đề xuất phương án nhỏ nhất và giải thích trade-off.

## 8. Success criteria

- **SC-001**: Với request thành công mới, Prompt và Response trong popup UI không còn `—` khi backend có dữ liệu; test tích hợp vượt ranh giới Keeper/UI phải thất trước khi sửa và pass sau khi sửa.
- **SC-002**: Các test formatter và render kiểm tra đầy đủ các biên 999/1.000/999.999/1.000.000, M/B, null và TTFT.
- **SC-003**: Diagnostic NVIDIA không chứa fixture bí mật; kiểm tra thông qua logger thật; test giữ nguyên response/outcome khi logging lỗi.
- **SC-004**: Build Windows và các test liên quan pass; các thay đổi chưa được kiểm chứng phải được liệt kê riêng, không tính là hoàn thành.
- **SC-005**: Bản cài đặt sau khi được người dùng đồng ý cập nhật phải hiển thị đúng trên UI; chỉ sửa source chưa đủ để nghiệm thu.

## 9. Nhật ký kiểm chứng triển khai

- 2026-12-26: 103 test liên quan NVIDIA và monitor pass, gồm test thật `public request → Keeper pipeline → event bus → relay → UI store riêng`. Fixture kiểm tra Prompt có nội dung client gửi, Response/tokens khớp store backend.
- Đã thêm giới hạn 4 MiB cho các event monitor trong journal hiện có, giới hạn 50 request còn trong ring; không tăng size mặc định của body.
- Đã kiểm tra ghi snapshot qua `KeeperControlService` và replay cùng event không cộng lại token.
- Kiểm tra cách ly generation qua store/unit vẫn có kết quả không nhất quán với source/IL đã biên dịch; chưa chấp nhận hạng mục này là hoàn thành. Cần làm rõ trước khi coi yêu cầu không ghép generation là đạt.
- Chưa cài đặt/khởi động lại app đang chạy;验收 trực quan UI chưa thực hiện.

## 10. Rà soát độc lập và bước chốt

OCR Delegate đã rà 20/20 file được chọn. Hai file Razor bị OCR loại vì định dạng không được hỗ trợ; không tính là đã review. Các finding sau được đối chiếu source trước khi sửa:

- Diagnostic không được sao chép giá trị bí mật từ `code`/`param` chỉ vì chúng khớp regex identifier. Cần test riêng, không chỉ thử trong `detail`.
- Journal phải duy trì giới hạn byte khi eviction do giới hạn 1.024 event và khi event monitor bị trace/log chen vào.
- Đồng bộ phải phân biệt generation và cursor; không để generation đầu tiên chiếm vĩnh viễn UI. Cần kiểm thử thứ tự arrival khác thứ tự sự kiện.
- Token replay chỉ được cộng vào ngày hiện tại khi snapshot thuộc ngày đó; không dùng thời điểm reconnect thay thời điểm xảy ra sự kiện.
- Đăng ký DI phải được kiểm chứng với container thật. Nhận định .NET không tự đăng ký concrete cho factory interface là sai; không thêm đăng ký trùng chỉ để theo một claim sai.

Thứ tự thực hiện: test RED → sửa privacy → sửa journal → kiểm chứng generation/token/DI → build và test liên quan → convergence. Không cài đè app khi chưa nghiệm thu.

### Kết quả kiểm chứng sau rà soát

- Đã chạy test privacy RED với nội dung bí mật trong `code/param/requestId`; diagnostic chỉ cho phép error code đã biết, đường trường JSON có allowlist và UUID hợp lệ.
- Đã kiểm tra journal với 120 snapshot xen kẽ 12.000 trace event; phép thử này pass, chưa quan sát được hành vi sai được mô tả trong review. Không tuyên bố đã tái hiện được lỗi.
- Đã thêm kiểm thử replay trong cùng generation, generation cũ đến sau và replay snapshot qua nửa đêm. Generation hiện được chọn theo thời điểm snapshot mới nhất, không phải arrival; hạn chế đồng hồ lệch giữa các máy vẫn cần kiểm chứng部署.
- Full suite: 2.279 test, 2.231 pass, 3 fail, 45 skip. Các fail: `DownloadUpdateAsync_NetworkStallsAfterProgress_IdleWatchdogTerminatesAttempt`, `AppPublish_WithMaui110_DoesNotIncludeWindowsAiRuntime`, `LegacyMigrationBootstrap_PublishesGuiSubsystem`. Không sửa các file thuộc phạm vi khác để làm xanh suite.
- Build Windows app và Keeper xanh sau khi sửa; chạy lại nhóm liên quan sau chỉnh sửa cuối để xác nhận bản正在 kiểm tra.
- Chưa có test dựng đúng container MAUI; nhận định DI concrete chưa được chứng minh. Chưa thực hiện nghiệm thu trực quan trên UI đang cài.

### Kết quả subagent review và sửa cuối (2026-12-27)

Subagent đã báo cáo bốn regression test RED rồi sửa bốn defect trong journal và bộ đếm token remote. Controller đã đọc thay đổi hiện tại và chạy lại independently; không chỉ dựa vào báo cáo của subagent.

- Controller chạy lại 114 test thuộc `MonitorProjectionTests`, `ProxyRequestHandlerTests`, `ApiMonitorStoreTests`, `NumberFormatTests`, `ChatBodyTests`, `ChatCompletionsProtocolTests`, `OwnerEventRelayCursorTests`: 114 pass, 0 fail.
- Subagent báo build Windows app và Keeper pass, 0 warning / 0 error.
- Full suite do subagent chạy: 2.283 test, 2.234 pass, 45 skip, 4 fail. Ba test stream/usage/update-network pass khi chạy riêng; `AppPublish_WithMaui110_DoesNotIncludeWindowsAiRuntime` vẫn fail khi chạy riêng. Không sửa file thuộc phạm vi khác để làm suite xanh.
- Privacy của `code/param/requestId`, `MonitorSnapshot` và grouping trong relay không có defect mới được subagent xác minh nên không sửa thêm trong lượt này.
- Vẫn chưa cài đặt/deploy/restart app; chưa nghiệm thu UI trực quan. Selection generation theo thời điểm snapshot vẫn phụ thuộc đồng hồ giữa các tiến trình. DI MAUI và acceptance trên app đang cài remains chưa kiểm chứng.
- Các lỗi NVIDIA 422/400/503 chưa được coi là đã sửa; bản chẩn đoán chỉ thu thêm bằng chứng.

## 11. Quy ước hoàn thành và quản lý thay đổi

- Mỗi hạng mục chỉ được đánh dấu hoàn thành khi có kết quả kiểm thử tương ứng.
- Spec này là nguồn sự thật cho phạm vi hotfix; không tạo tài liệu kế hoạch trùng lặp.
- Không tự sửa các file thuộc startup/package hygiene hoặc release workflow đang có thay đổi song song.
- Không commit, push, tạo worktree, cài đè hoặc restart app nếu chưa có yêu cầu phù hợp.
- Các lỗi NVIDIA 422/400/503 vẫn cần nguyên nhân cụ thể; bản diagnostic chỉ là bước thu bằng chứng, không được báo là đã sửa lỗi upstream.
