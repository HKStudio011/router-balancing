# T008 — Real-Process Spike Results

**Ngày:** 2026-11-28

**Phạm vi:** Throwaway Socket Owner + Keeper G1/G2/G3 + fake provider, gRPC over Windows named pipes. Không dùng real LLM, MAUI UI, production DB hoặc updater.

## Verification

Build:

```powershell
dotnet build "scratch/keeper-handoff-spike/KeeperHandoffSpike.csproj" --nologo -v q
# Build succeeded. 0 Warning(s), 0 Error(s)
```

Self-test:

```powershell
dotnet "scratch/keeper-handoff-spike/bin/Debug/net10.0/KeeperHandoffSpike.dll" self-test
```

Kết quả cuối cùng: **PASS**.

```text
PASS continuity: old stream + old/new non-stream completed without client retry
PASS holding: G2 dispatch=0 until activation; queued cancellation did not dispatch
PASS rollback: never-dispatched envelope requeued once with same request ID
PASS same public connection: 0HNQCNTBDR1KJ across two generations
PASS transport: 105 queued calls held outside dispatch and completed after activation
PASS protocol: incompatible major rejected
```

## Các bằng chứng đạt được

- Public Owner process sống xuyên các Keeper generations; một stream client dùng cùng connection `0HNQCNTBDR1KJ` trước và sau handoff.
- Streaming nhận đủ `old-stream/1` và `old-stream/3`; non-streaming nhận đúng body thực, không synthetic response.
- G2/G3 có `dispatch=0` trong Holding; 105 calls được giữ ngoài dispatch rồi hoàn tất sau activation.
- Queued cancellation không tạo dispatch.
- Rollback `WithdrawPending` trả envelope chưa dispatch, `Reactivate(old)` rồi requeue với cùng request ID và đúng một terminal outcome.
- Protocol major không tương thích bị từ chối.
- Old generation phải drain xong và sản sinh drain certificate trước activation.

## Bài học đưa vào production design

1. Kestrel named-pipe gRPC phải cấu hình `HttpProtocols.Http2`; lỗi mặc định là `HTTP_1_1_REQUIRED`.
2. Keepalive phải giữ cùng pending `MoveNext`; tạo read mới sau mỗi keepalive gây concurrent read và premature EOF.
3. Seal phải bao gồm response finalization. Public terminal có thể tới trước khi `responseWriters` về 0; activation cần chờ certificate, không chỉ chờ client task.
4. `Reactivate(old)` khi rollback làm old mở ingress trở lại; forward update tiếp theo phải `CloseIngress(old)` trước khi seal.
5. Test connection continuity phải tách data client/control client. Một dedicated stream client với một connection tránh nhầm connection pooling bình thường của HttpClient với update-induced reconnect.
6. C# không thể kế thừa hai generated gRPC service base classes; request/control services cần hai classes dùng chung state.
7. `EnableMultipleHttp2Connections=true` cho phép >100 outstanding calls mà không dùng transport làm hidden queue.

## Giới hạn

Spike chỉ chứng minh tính khả thi của transport và handoff cơ bản. Nó không chứng minh production auth, engine parity, UI relay, packaging, rollback sau crash hoặc update thực tế. Scratch đã được xoá sau khi ghi bằng chứng; không promote trực tiếp thành production code.
