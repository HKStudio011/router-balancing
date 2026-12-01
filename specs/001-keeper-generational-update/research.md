# Phase 0 Research: Keeper Generational Update

## R-001 — Process topology

**Decision:** Dùng một `RouterBalancing.SocketOwner` ổn định, các `RouterBalancing.Keeper` thay thế được và MAUI UI độc lập với lifetime Keeper.

- Socket Owner là public HTTP endpoint duy nhất, sở hữu client connections, request registry, ingress pointer và dispatch lease.
- Keeper sở hữu priority queue, dispatcher, execution list và response production cho request được gán.
- UI là control plane; không giữ public listener và không được phép kill Keeper khi UI thoát.
- Có tối đa một handoff và hai serving generations chưa retire. Socket Owner không load generation DLL in-process.

**Rationale:** Không cần chuyển TCP socket hay `HttpContext`; public connection sống vì Socket Owner sống. Tách UI khỏi Keeper cho phép old/new Keeper chạy side-by-side mà không mở hai cửa sổ UI.

**Alternatives considered:** Subprocess chỉ tạo lúc update (không sở hữu connections từ đầu); Keeper + app trong cùng generation có UI (hai UI/single-instance conflict); front proxy thuần TCP không hiểu request (không đủ rollback/priority/cancel semantics).

## R-002 — Internal transport

**Decision:** Dùng **grpc-dotnet over HTTP/2 on Windows named pipes** cho control plane và một server-streaming RPC cho mỗi public request.

- Socket Owner giữ một `GrpcChannel`/endpoint riêng cho mỗi generation.
- `Execute(RequestEnvelope) → stream<ResponseFrame>` dùng chung cho streaming và non-streaming.
- Public SSE keepalive do Socket Owner tạo sau `Accepted`; response frames chỉ mang accepted/status/content/terminal thực.
- Public `RequestAborted` hủy RPC tương ứng; Keeper truyền token vào queue wait/upstream.
- Không dùng một bidirectional stream chung cho toàn generation ở v1 để tránh tự xây per-request cancellation/credit và head-of-line blocking.

**Rationale:** Contract có version, streaming/cancellation/flow-control có sẵn; named pipes tránh cấp phát port và tích hợp Windows ACL. Microsoft hỗ trợ Kestrel `ListenNamedPipe` và `SocketsHttpHandler.ConnectCallback` trên .NET 10.

**Alternatives considered:**

- **Loopback HTTP/Kestrel/HttpClient:** ít dependency và có thể proxy gần như trực tiếp, nhưng phải tự thiết kế acceptance/response framing, version negotiation, multiplexing và auth. Chọn làm fallback chẩn đoán, không chọn v1.
- **Custom named-pipe framing:** phải tự xử lý partial reads, multiplexing, cancellation, credits, versioning và reconnect; bị loại.
- **gRPC over loopback TCP:** giữ lợi ích gRPC nhưng mất named-pipe ACL và thêm port/token management; là fallback nếu named pipes gặp policy vấn đề.
- **HTTP.sys/socket handoff:** không cần vì Socket Owner terminate public HTTP; không giải quyết request ownership.

**References:**

- [gRPC over named pipes on .NET 10](https://learn.microsoft.com/en-us/aspnet/core/grpc/interprocess-namedpipes?view=aspnetcore-10.0)
- [gRPC performance/flow control](https://learn.microsoft.com/en-us/aspnet/core/grpc/performance?view=aspnetcore-10.0)
- [gRPC deadlines and cancellation](https://learn.microsoft.com/en-us/aspnet/core/grpc/deadlines-cancellation?view=aspnetcore-10.0)
- [gRPC message limits](https://learn.microsoft.com/en-us/aspnet/core/grpc/configuration?view=aspnetcore-10.0)

## R-003 — Dispatch barrier và drain certificate

**Decision:** Giữ đúng quy tắc người dùng đã chốt: old generation xử lý hết queue và execution trước, new generation sau đó mới dispatch. Bổ sung **sealed quiescent point** thay vì poll hai counter độc lập.

Old được seal chỉ khi không còn:

1. accepted/queued work;
2. dispatched work chưa terminal;
3. response/final outcome chưa finalize với Socket Owner;
4. dispatch preparation, slot reservation, retry/requeue đang chạy;
5. khả năng admission/dispatch mới.

Sau certificate hợp lệ, Socket Owner durable commit dispatch lease cho new rồi mới gọi `Activate`. Old đã sealed nên transient không có dispatcher được phép, nhưng tuyệt đối không có hai dispatchers.

**Rationale:** Execution count có thể về 0 trước response finalization; retry/requeue có thể làm queue “sống lại”; parked request có thể queue-resident nhưng đã từng dispatch. Seal là điểm linearize cần thiết để hai số 0 có ý nghĩa.

**Alternatives considered:** Activate khi old chỉ hết queue nhưng còn stream đang trả (không đúng quyết định old-first của người dùng); chờ `TotalInFlight == 0` đơn thuần (race); dùng `DrainGate` hiện tại cho old (sai vì gate đó freeze queued work còn old phải tiếp tục drain).

## R-004 — Request ownership và rollback

**Decision:** Mỗi request có `RequestId + GenerationId + OwnershipRevision + InternalAttempt + EverDispatched`.

- Chỉ `Pending && EverDispatched=false` và source đã fence mới được reassign.
- Park/requeue không reset `EverDispatched`.
- Rollback và activation commit có một linearization winner.
- Sau activation commit không automatic rollback về old; recovery đi forward.
- Controlled pre-activation failure dùng `WithdrawPending` sau khi quiesce admission; unknown/crash state bị quarantine, không speculative replay.
- Rollback merge giữ `AdmissionOrder`, priority/cancel state và áp dụng lại luật queue hiện tại.

**Rationale:** Queue membership không chứng minh chưa có upstream side effect; generation-only matching bị ABA khi request quay lại generation cũ.

**Alternatives considered:** Restore snapshot cho mọi queued request (tạo duplicate và response không có client); replay nếu không nhận được ack (không chứng minh được chưa dispatch); automatic post-activation rollback (có thể chạy đôi và không undo side effects).

## R-005 — Backpressure và holding capacity

**Decision:** Mặc định builder cho v1:

- Tối đa **256 Holding requests**.
- Tối đa **256 MiB buffered public request bodies** trong Socket Owner cho generation Holding.
- Giới hạn gRPC message hữu hạn **32 MiB**, phù hợp public body limit hiện tại; request vượt limit bị reject trước acceptance, không chọn unlimited.
- `EnableMultipleHttp2Connections=true` trên custom handler; test >100 held requests để không tích request vô hình trong `GrpcChannel`.
- Named-pipe read/write buffers và mọi application queue đều finite; writes được await để truyền backpressure.

Khi đạt request/byte cap, Socket Owner trả retryable `503 + Retry-After` trước acceptance; các request đã nhận không bị đóng và dispatch không mở sớm.

**Rationale:** Old có thể drain vô hạn nếu upstream stall; unlimited Holding sẽ làm cạn bộ nhớ. HTTP/2 flow control không phải application memory bound và default streams/connection không được phép trở thành queue ngoài Keeper.

**Alternatives considered:** Unlimited queue (rủi ro OOM); chỉ tăng `MaxStreamsPerConnection` (không giải quyết memory/backpressure); body chunking ngay v1 (có thể bổ sung sau khi cần >32 MiB, chưa cần cho current public limit).

**Reference:** [NamedPipeTransportOptions](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.server.kestrel.transport.namedpipes.namedpipetransportoptions?view=aspnetcore-10.0) — buffer null/0 có thể tắt backpressure.

## R-006 — Security và public authentication

**Decision:** Defense theo hai lớp peer/resource:

1. Named pipes dùng `CurrentUserOnly`, cùng Windows account và elevation; endpoint theo generation GUID. Không cấp caller quyền tạo server instance và không impersonate.
2. Socket Owner cấp một high-entropy capability riêng cho generation qua protected bootstrap (stdin, không command line/log). Mọi internal RPC, kể cả stream/control/cancel, kiểm tra capability + generation/handoff authority.
3. UI/updater dùng role connection records trong runtime directory có current-user ACL, secret fields bảo vệ bằng DPAPI CurrentUser và rotate theo owner epoch. Elevated updater chỉ ghi staging/metadata; unelevated broker gọi prepare và Owner độc lập revalidate package trước khi launch.

Public client credentials được forward tới Keeper và Keeper thực hiện cùng API-key validation hiện tại. Socket Owner **không** tin `ClientKeyId` do caller khai báo; Keeper chỉ gán metadata sau khi validate. Như vậy Owner không phải load auth/DB logic và IPC không trở thành đường bỏ qua client authentication.

**Rationale:** “Internal” hoặc loopback không phải authentication. ACL kiểm soát OS principal, capability kiểm soát operation; hai lớp không thay thế nhau. Giữ auth ở Keeper giảm thay đổi buộc update Socket Owner.

**Alternatives considered:** Chỉ loopback + bearer token trên command line (port/secret exposure); chỉ pipe ACL (không phân quyền method và không chống mọi code cùng user); đưa toàn bộ public auth vào Owner (làm Owner phụ thuộc DB/auth churn).

**Focused security review notes:** Không có source implementation nên đây là design constraints, không phải confirmed vulnerability findings. Khi có code cần kiểm chứng final pipe ACL, elevation/session behavior, method authorization và secret-free logs bằng dummy principals.

**References:**

- [Named-pipe gRPC security](https://learn.microsoft.com/en-us/aspnet/core/grpc/interprocess-namedpipes?view=aspnetcore-10.0#configuring-pipesecurity-for-named-pipes)
- [IPC security considerations](https://learn.microsoft.com/en-us/aspnet/core/grpc/interprocess?view=aspnetcore-10.0#security-considerations)
- [Named pipe security and access rights](https://learn.microsoft.com/en-us/windows/win32/ipc/named-pipe-security-and-access-rights)

## R-007 — Packaging và updater

**Decision:** Dùng immutable versioned generation directories; Socket Owner nằm ngoài các generation và updater chỉ stage/validate, không quyết định dispatch.

```text
<InstallRoot>/
  router-balancing.exe                 # stable launcher/startup target
  SocketOwner/                         # không đổi trong generation updates
  Generations/<version>_<rid>_<hash>/
    bundle.json
    App/                               # self-contained MAUI UI
    Keeper/                            # self-contained Keeper
  Updater/<version-or-hash>/
  staging/<update-id>/                 # unique, same volume
  state/current.json
  state/previous.json
  state/handoffs/<update-id>.json
  quarantine/
```

- Release/content ID khác runtime generation GUID.
- Stage trên cùng volume, validate rồi `Directory.Move` vào immutable generation path; không chạy binary từ staging.
- Normal generation update không chạy `AppDirProcessKiller`, không ghi đè A, không chờ A exit.
- Socket Owner start/stop generations bằng registered handles + generation ID; mỗi generation có helper job riêng nếu dùng job object.
- UI và Keeper độc lập; `SingleInstanceGuard` đổi thành single-UI + single-SocketOwner, cho phép hai Keepers.
- Startup registration trỏ stable launcher, không trỏ versioned UI path.
- Giữ current + previous known-good + mọi draining generation; cleanup deferred, không kill unknown process để xóa file.

**Rationale:** Side-by-side self-contained payload tránh file lock/runtime mixing; dispatch activation là protocol decision, không phải file-copy side effect.

**Alternatives considered:** In-place overwrite + exempt SocketOwner (vẫn ghi đè old Keeper); rename running directory/exe (không phải transaction); junction `current` (reparse/ACL complexity); global process killer (PID reuse/tree kill có thể diệt nhầm); app-owned kill-on-close job cho Keeper (UI exit giết draining Keeper).

**References:**

- [Directory.Move](https://learn.microsoft.com/en-us/dotnet/api/system.io.directory.move?view=net-10.0)
- [.NET publishing/self-contained size](https://learn.microsoft.com/en-us/dotnet/core/deploying/)
- [Windows Job Objects](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects)
- [ZIP/TAR extraction best practices](https://learn.microsoft.com/en-us/dotnet/standard/io/zip-tar-best-practices)

## R-008 — Migration từ legacy

**Decision:** Cần **bridge release** trước architectural migration.

1. **Release N (bridge):** vẫn flat layout/restart, ship migration-aware updater.
2. **Release N+1 (migration):** bridge updater cài layout mới ngoài legacy appDir, cho phép planned disconnection cuối cùng, start Socket Owner + first Keeper, repoint startup sang stable launcher; giữ legacy để offline rollback.
3. **Release N+2 trở đi:** zero-disconnect generational update.

**Rationale:** Zip mới không thay được behavior của updater đang chạy từ bản cũ; socket của legacy process không thể được Socket Owner mới nhận lại.

**Alternatives considered:** Trực tiếp cài side-by-side bằng updater hiện tại (old updater vẫn kill/wait/overwrite); hứa zero-disconnect ngay lần migration đầu (không khả thi). Signed standalone migration installer là thay thế ngoài phạm vi mặc định.

## R-009 — Shared state, UI control và schema compatibility

**Decision:**

- UI nói chuyện với Keeper qua Socket Owner control relay để aggregate hai generations trong handoff: queue/execution snapshots, cancel/priority, handoff status và generation-scoped event forwarding.
- UI CRUD settings/client keys/providers phải phát invalidation tới tất cả live generations; new generation đọc state mới nhất khi start.
- Socket Owner route cancel/priority bằng request ownership registry, không route theo “currently active” đơn giản.
- UI adapters thay các in-memory singleton đang chia sẻ giữa MAUI và `ProxyHost` (`ITraceFeed`, `IApiMonitorStore`, dataset stats, quota invalidation) bằng generation-aware control/event contracts.
- Chỉ UI/migration owner được chạy EF migrations; Holding Keeper không migrate. Side-by-side update chỉ cho phép expand-only, backward-compatible shared schema. Breaking schema/state hoặc Socket Owner protocol major cần maintenance flow riêng.
- SQLite WAL cho phép side-by-side runtime access nhưng phải test cross-process writers/busy behavior; không chạy concurrent schema migrations.

**Rationale:** Tách process phá vỡ các singleton đang dùng chung trong MAUI + proxy container; nếu bỏ qua, UI realtime và config invalidation sẽ regress. Binary rollback không undo schema migration.

**Alternatives considered:** UI nối trực tiếp từng Keeper (phải tự aggregate/failover và dễ route nhầm); cho mỗi Keeper tự migrate (concurrent/irreversible schema risk); giữ singleton giả lập trong UI (không nhận worker events).

## R-010 — Persistent handoff journal vs queue snapshot

**Decision:** Giữ deployment/handoff journal cho generation state, package hash, lease commit và recovery. Không restore request bằng surrogate context/response null. ClientExchange/body chỉ sống trong Socket Owner cho planned handoff.

**Rationale:** Socket Owner sống xuyên update nên không cần persist public request để chạy lại. Journal giúp updater/process recovery chọn forward state nhất quán, nhưng không biến crash thành exactly-once.

**Alternatives considered:** `queue-snapshot.json` + restart execution (vấn đề ban đầu); persistent replay mọi request sau crash (có thể duplicate và vẫn mất public connection).

## R-011 — Minimum viable spike

**Decision:** Trước khi tách toàn bộ engine, xây throwaway real-process spike gồm Socket Owner + Keeper G1/G2 + fake provider:

1. Giữ một public streaming request và một non-streaming request của G1.
2. Start G2 Holding; gửi request mới và chứng minh dispatch=0.
3. Drain/seal G1 theo old-first rồi activate G2.
4. Hoàn tất mọi request trên cùng public connections; G1 chỉ exit sau finalization.
5. Kiểm tra queued cancel, active cancel, rollback pre-activation, protocol mismatch và >100 Holding requests.
6. Kiểm tra bounded slow-reader memory và missing/wrong internal capability bị từ chối.

**Rationale:** Spike kiểm chứng giả định quan trọng nhất—connection continuity và dispatch fencing—trước khi trả chi phí tách engine/UI/updater. Spike không được promote trực tiếp thành production code.
