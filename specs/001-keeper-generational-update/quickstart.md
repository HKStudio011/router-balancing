# Quickstart Validation: Keeper Generational Update

## 1. Prerequisites

- Windows x64, .NET 10 SDK và các workloads hiện tại của repo.
- Không dùng real LLM/provider quota; mọi end-to-end scenario dùng fake provider có thể delay, đếm dispatch và ghi nhận cancellation.
- Chạy real-process suite trên một installation root tạm, không phải `D:\Program Files\Router Balancing` hoặc production `%AppData%/router-balancing`.
- Không chạy song song một `dotnet test` khác trên cùng test output. Baseline đầu tiên gặp handshake mismatch trước khi vào test cases; cần rerun isolated để xác lập baseline trước implementation.

## 2. Build và regression cơ bản

```powershell
dotnet build "router-balancing/router-balancing.csproj" -f net10.0-windows10.0.19041.0 --nologo -v q
dotnet test "router balancing test/router balancing test.csproj" --nologo
```

Expected:

- Build kết thúc 0 errors.
- Existing public request/auth/cancel/priority/stream/non-stream/retry/failover tests giữ kết quả.
- Nếu runner lại handshake mismatch, ghi nhận là runner/infrastructure failure, không ghi “tests pass” hoặc gán cho feature.

## 3. Throwaway spike — chứng minh giả định cốt lõi

Spike chỉ chứa Socket Owner, Keeper G1/G2, fake provider và test client; không dùng production UI/updater/database.

### 3.1 Connection continuity

1. Start Socket Owner và G1 `Active`.
2. Mở một streaming request `R-stream` và một non-streaming request `R-old` qua public endpoint.
3. Ghi public connection IDs và Socket Owner PID.
4. Start G2 `Holding`, gửi `R-new` non-streaming.
5. Drain/seal G1 theo old-first rồi activate G2; không restart client.
6. Hoàn tất mọi request, retire G1 rồi gửi `R-after`.

Expected:

- Socket Owner PID và public connection IDs không đổi; client không reconnect/retry.
- `R-stream` nhận đúng sequence, không mất/trùng event; non-streaming không nhận synthetic 200 khi đang chờ.
- G2 dispatch=0 trước activation; G1 dispatch=0 sau seal.
- G1 chỉ exit sau khi response/finalization của nó đã xong.

### 3.2 Cancellation và rollback

1. Cancel `R-new` khi G2 Holding.
2. Lặp lại với một request khác rồi làm G2 controlled-fail trước activation.
3. Withdraw/reassign chỉ request chưa dispatch về G1 và resume.
4. Tạo unknown ownership state bằng test fault injection.

Expected:

- Queued cancel không tạo upstream attempt.
- Controlled rollback không mất/chạy trùng request và public connections vẫn sống.
- Unknown state bị quarantine; không speculative replay.
- Public active cancel truyền tới fake upstream và giải phóng request state.

Spike được bỏ sau khi ghi nhận kết quả; không promote trực tiếp thành production code.

## 4. Real-process acceptance suite

Sau khi implement production projects, chạy fixture real-process tương đương:

```powershell
dotnet test "router balancing test/router balancing test.csproj" --nologo
```

Suite phải bao phủ ma trận sau.

### A. Old generation có mọi loại công việc

| Old G1 state | New request | Expected barrier |
|---|---|---|
| Đang upstream dispatch | Streaming + non-streaming tới G2 | G2 không reserve slot/dispatch cho tới khi old seal |
| Pending chưa dispatch | Highest tới G2 | Old pending được drain trước; new Highest không vượt generation |
| Parked đã từng dispatch | Request mới | `EverDispatched` không reset; không reassign như never-dispatched |
| Execution slot đã exit nhưng response chưa finalize | Request mới | Chưa seal/activate; old không retire |
| Retry/requeue đang chạy | Request mới | `SchedulerActivityCount` ngăn seal tới quiescent point |
| Upstream stall | Nhiều request mới | G2 Holding vô hạn theo spec; capacity vẫn bounded |

### B. Cutover và stale messages

- Request admission race ingress cutover: đúng một generation sở hữu, không generationless interval.
- Cancel/priority race activation hoặc rollback: linearized outcome đúng, FIFO/priority cuối cùng được giữ.
- Duplicate/delayed ready, drain certificate, activation ack, response frame: idempotent hoặc reject.
- Request chuyển N → G → N: message từ ownership revision đầu bị reject.
- Update thứ hai khi một handoff còn chạy: reject/serialize, không generation thứ ba.
- Activation ack bị mất sau durable commit: recovery đi forward với new, không reactivate old.

### C. Backpressure và capacity

1. Giữ 256 requests trong G2 Holding qua Keeper transport.
2. Kiểm tra tất cả thực sự nằm trong bounded Keeper queue, không tích vô hình trong transport.
3. Kiểm tra request 257 ở limiter và public overflow ở cap nhỏ để tránh biến acceptance test thành socket-exhaustion test.
4. Pause public reader khi fake provider tạo nhiều frames, sau đó resume.

Expected:

- Request vượt cap nhận `503 + Retry-After` trước acceptance; các request cũ không đổi.
- Dispatch vẫn không mở sớm; memory/queue/pipe buffers có giới hạn.
- Resume nhận đủ frame đúng thứ tự, không nhận frame của request khác.
- Message >32 MiB bị reject theo explicit limit, không chọn unlimited.

### D. Security

- Missing/wrong per-generation capability trên unary và streaming RPC: deny.
- Caller từ OS principal/elevation không hợp lệ: pipe ACL deny; role connection record cũ sau Owner restart cũng bị deny.
- Public request không có API key hợp lệ: vẫn 401 như trước, không đi đường IPC bypass.
- Stale generation cố cancel/activate/withdraw request mới: deny và state không đổi.
- Elevated updater chỉ ghi được staging/metadata; mọi Owner control/activate từ principal này bị deny và unelevated broker/Owner revalidate package trước launch.
- Kiểm tra runtime role records, process command line, logs, trace và exception: không capability, API key hoặc request/response body lộ ra ngoài protected secret fields.

## 5. Packaging và process lifetime

Trên installation root tạm:

1. Publish hai self-contained payloads khác nhau vào hai release IDs.
2. Ghi hash toàn bộ old generation trước khi stage new.
3. Start new Holding, handoff, retire old rồi cleanup.

Expected:

- Hash old không đổi trong toàn bộ flow; hai payloads chạy side-by-side.
- Socket Owner sống qua UI exit, updater exit, Keeper handoff và old cleanup.
- Retire A không ảnh hưởng B, Owner, updater hoặc unrelated process.
- Startup sau reboot đi qua stable launcher/current manifest, không vào deleted generation.
- Corrupt signature/hash, traversal, reparse point, wrong RID, incompatible protocol, duplicate release ID khác hash, disk full và cross-volume staging đều để old nguyên vẹn.
- Unknown file locker làm cleanup deferred/report, không gọi broad process killer.

## 6. UI và shared-state parity

1. Mở trace/monitor/dataset/log/update observability trong lúc hai generations tồn tại.
2. Hủy/đổi priority request thuộc old và new.
3. Sửa settings/client keys/providers/proxies/quota từ UI.

Expected:

- Events có generation/request identity rõ ràng, không mất hoặc apply nhầm sau cutover.
- Cancel/priority route theo request ownership, không theo active generation.
- Mọi live generation nhận invalidation; không dùng stale auth/quota/settings.
- Không có concurrent EF migration; side-by-side schema chỉ expand-only/backward-compatible.
- Cross-process SQLite WAL writers không tạo persistent lock/corruption; lỗi busy được xử lý và log rõ.

## 7. Legacy rollout

1. Dùng actual released single-process version để lên bridge release N.
2. Từ bridge chạy migration N+1 vào root mới; fault-inject trước activation.
3. Sau migration thành công, thực hiện N+2 bằng generational handoff.

Expected:

- Failure trước activation khôi phục legacy exe/startup, không xóa legacy.
- N+1 được phép planned disconnection cuối cùng và không tính SC-001.
- N+2 mới là lần đầu phải đạt toàn bộ zero-disconnect acceptance criteria.

## 8. Evidence cần giữ với implementation report

- Build/test commands và exit codes, số test pass/fail rõ ràng.
- Public connection IDs, Owner/generation PIDs và handoff timeline cho mỗi acceptance scenario.
- Fake provider dispatch/attempt counters chứng minh không duplicate và không overlap dispatch leases.
- Holding memory/queue counters ở capacity và slow-reader test.
- Package hashes trước/sau update và rollback/recovery journal kết quả.
- Mọi baseline failure môi trường được tách riêng, không tính là pass hoặc feature regression.
