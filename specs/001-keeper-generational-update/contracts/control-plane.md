# Control Plane và Data Plane Contract

## 1. Endpoint identity và security

- Mỗi generation có named-pipe endpoint riêng, dẫn xuất từ runtime `GenerationId` (GUID), không dùng version làm identity.
- Pipe server dùng `CurrentUserOnly`; Socket Owner và Keepers chạy cùng user/elevation. Không cho caller quyền tạo server instance và không impersonate.
- Socket Owner cấp capability ngẫu nhiên tối thiểu 256-bit cho từng generation qua protected stdin bootstrap. Capability truyền bằng gRPC metadata `x-router-capability`, không xuất hiện trong command line, proto field, trace, exception hoặc log.
- Mọi RPC, gồm stream, cancel, priority, configuration và handoff commands, đều authorize capability + generation. Handoff commands còn kiểm tra `HandoffId + HandoffEpoch + CommandRevision`.
- Socket Owner không chấp nhận `GenerationId` hoặc `ClientKeyId` từ caller như bằng chứng quyền sở hữu. Registry và channel peer là nguồn authority.
- Keeper nhận raw public credentials trong `public_headers` và thực hiện cùng API-key validation hiện hành. Chỉ allowlist headers cần thiết; internal metadata không được forward từ public caller.

## 2. Request lifecycle qua RPC

1. Socket Owner atomically tạo registry entry `(RequestId, GenerationId, OwnershipRevision)` rồi gọi `Execute`.
2. Keeper validate public request/auth. Lỗi trước acceptance trả `Terminal` tương ứng và không tạo queue entry.
3. Request hợp lệ được enqueue rồi phát `Accepted`. Socket Owner mới commit early `200 text/event-stream` nếu `is_stream=true`.
4. Với streaming, Socket Owner tự gửi `: keep-alive\n\n` mỗi 5 giây tại line boundary cho tới khi có terminal; không phụ thuộc Keeper process tiếp tục sống để giữ nhịp này.
5. `ResponseStarted` và `BodyChunk` được map theo sequence tới đúng public response. Nếu stream đã early-200, status/header sau không được overwrite public head.
6. Non-streaming không có synthetic response sau `Accepted`; chỉ status/body thực mới được gửi.
7. `Terminal` đóng request registry sau khi writer/finalization hoàn tất. Duplicate terminal cùng revision là idempotent; stale revision bị reject/log không chứa body.
8. Public `RequestAborted` hủy RPC. Keeper truyền cancellation vào queue/upstream theo hành vi hiện tại. Cancel/priority từ public API được Socket Owner route bằng registry, không chỉ theo generation active tạm.

## 3. Handoff protocol

### Prepare

- Socket Owner start new ở `HoldingStandby`, `dispatch_allowed=false`.
- `Handshake` phải xác nhận exact protocol major, negotiated minor/capabilities, release identity và process start identity.
- Chưa handshake thành công thì chưa có ingress cutover.

### Atomic ingress cutover

1. `OpenIngress(new)` được xác nhận ở `HoldingIngress`, dispatch vẫn đóng. Nếu thất bại, không có thay đổi routing.
2. Socket Owner atomically đổi ingress pointer old → new. Pointer trong registry là routing authority; mọi admission linearize trước hoặc sau cutover, không generationless.
3. Socket Owner gọi `CloseIngress(old)` để ghi nhận trạng thái và fence mọi admission trực tiếp còn sót. Sau pointer cutover, Owner không gửi request mới cho old kể cả acknowledgement này bị trễ.

Đây không phải distributed transaction giả định hai process đổi state cùng lúc. New đã Holding an toàn trước cutover; old không còn nhận work từ Owner sau cutover và vẫn tiếp tục dispatch queue hiện có. New được enqueue/cancel/priority nhưng không reserve execution hay tạo upstream side effect.

### Seal và activation

1. Socket Owner gọi `TrySeal(old)` theo revision. `NotReady` không thay đổi old dispatcher và có thể retry sau.
2. `Sealed` chỉ trả khi old quiescent tại serialized point: Q/F/B/response-finalization đều xong và admission/dispatch/retry/requeue đã đóng.
3. Socket Owner kiểm tra new vẫn ready, rồi durable ghi dispatch commit cho new **trước** khi gọi `Activate(new)`.
4. Old đã sealed nên trước `Activate` có thể transient không có dispatcher; không bao giờ có hai dispatch leases.
5. Nếu `Activate` lỗi sau durable commit, recovery đi forward với new; không tự rollback old.
6. Sau activation ack và mọi old writer đã đóng, old mới `Shutdown → Retired`.

### Pre-activation rollback

- Rollback và activation commit race tại một linearization point; chỉ một bên thắng.
- `WithdrawPending(new)` trước tiên đóng admission, quiesce validation và fence generation. Response chỉ chứa request `Pending && EverDispatched=false`.
- Socket Owner tăng `OwnershipRevision`, giữ `RequestId/AdmissionOrder/priority/cancel state` rồi enqueue target bằng dedupe key mới.
- Old chưa sealed thì `Reactivate(old)` khôi phục ingress/dispatch. Old đã sealed chỉ được reactivate nếu vẫn capable và commit chưa xảy ra.
- Nếu không có authoritative state hoặc target không thể xác nhận ownership, chuyển `RecoveryRequired`; không speculative replay.

## 4. UI và updater qua Socket Owner

Socket Owner cung cấp control endpoint nội bộ riêng cho UI/updater với role capabilities khác nhau.

### Role bootstrap và elevated updater

- Khi Socket Owner start, nó tạo runtime metadata directory với ACL chỉ current user, phát hành connection record riêng cho `ui` và `updater`. Mỗi record chứa pipe endpoint, owner epoch và capability tối thiểu 256-bit; secret fields được bảo vệ bằng DPAPI CurrentUser và không nằm trong command line/log.
- UI/updater đọc đúng role record khi start/restart. Owner rotate capability theo owner epoch và từ chối record cũ. Mọi call kiểm tra role + owner epoch + operation authority.
- OS account/elevation ACL là trust boundary chính; role capability phân quyền operation và chống stale/accidental cross-role calls, không được tuyên bố là chống lại mọi malicious code đã chạy cùng user với quyền đọc các record đó.
- Update thông thường chạy updater **unelevated**. Nếu cần elevated write vào install root, elevated updater chỉ verify/write staging và package metadata, không gọi Owner control và không launch UI/Keeper. Một unelevated update broker đọc package metadata và gọi `PrepareHandoff`; Socket Owner độc lập revalidate package signature, hash, manifest và final path trước khi launch generation unelevated.
- Nếu không thể revalidate hoặc không có unelevated broker hợp lệ, dừng trước ingress cutover. Elevated process tuyệt đối không được cấp quyền activate/retire generation.

| Operation | UI | Updater | Keeper |
|---|---:|---:|---:|
| Đọc handoff/generation/request observability | ✓ | ✓ | Chỉ generation của mình |
| Cancel/đổi priority public request | ✓ | ✗ | Chỉ request sở hữu |
| Invalidate configuration | ✓ | ✗ | Nhận từ Owner |
| Prepare handoff từ immutable payload đã verify | ✗ | ✓ | ✗ |
| Open/close ingress, seal, activate, withdraw | ✗ | ✗ | Chỉ Owner gọi |
| Shutdown Socket Owner | Chỉ explicit user action | ✗ | ✗ |

- UI nhận aggregated snapshots và generation-tagged trace/monitor/dataset/log events qua Owner relay.
- UI không được chọn trực tiếp dispatch lease; Owner là authority duy nhất.
- Updater/update broker chỉ cung cấp final payload path + release ID + package hash sau khi đã verify. Owner độc lập revalidate signature/hash/manifest, kiểm tra path nằm trong `Generations/` và không có reparse-point redirection trước khi launch.
- Keeper không được quyền tự activate, đổi ingress pointer hoặc start generation khác.

## 5. Limits, compatibility và error behavior

- Exact protocol major; additive minor/capabilities được negotiate. Major không khớp → reject trước ingress.
- `RequestEnvelope.body` và mọi gRPC message tối đa 32 MiB; mọi application queue và pipe buffer đều finite.
- Holding vượt 256 requests hoặc 256 MiB public bodies → Owner từ chối trước acceptance bằng retryable `503 + Retry-After`.
- `EnableMultipleHttp2Connections=true`; test 256 Holding requests và request thứ 257 để phát hiện transport queue ngoài Keeper.
- Không dùng RPC deadline làm update drain deadline. Old stall → new Holding vô hạn theo spec; timeout/hủy thuộc client và controlled user cancel. System có post-drain countdown (Owner-side, mặc định 2 phút): đồng hồ chỉ chạy khi hàng đợi + danh sách thực thi của old đã rỗng (residue finalization/submissions) — visible work được drain vô hạn theo spec, chỉ residue post-drain mới bị time-bound; user cancel không đổi.
- Sau public response started, lỗi được map bằng cùng in-band/stream semantics hiện hành; không cố đổi HTTP status đã commit.
- Log chỉ chứa IDs, state, counts, release/protocol version và reason đã redact; không chứa capability, API key, request/response body.
