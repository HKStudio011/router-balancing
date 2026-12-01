# Handoff Evidence — US2

Ngày chạy: 2026-11-29. Các test dùng public Kestrel + hai Keeper gRPC/named-pipe hosts và fake upstream có gate.

## Forward handoff matrix

Command:

```powershell
dotnet "router balancing test/bin/Debug/net10.0/router balancing test.dll" --filter-class "router_balancing_test.Processes.HandoffContinuityTests"
```

Kết quả: **2/2 passed**.

`OldQueueAndNewPriorities_HaveNoDuplicateOrOverlappingDispatch` kiểm tra old streaming đang chạy + old non-streaming trong queue, new Highest streaming + new Normal non-streaming trong Holding:

| Oracle | Kết quả |
|---|---:|
| Old upstream calls | 2 |
| New upstream calls trước activation | 0 |
| New upstream calls sau activation | 2 |
| Distinct upstream request IDs | 4 |
| `MaxActive` dùng chung giữa hai fake upstreams | 1 |
| Dispatch order | old, old, new Highest, new Normal |

`OldStreamingAndNonStreaming_FinishBeforeNewDispatch_OnSamePublicConnection` cũng assert `X-Connection-Id` của stream trước và sau handoff giống nhau và cả old/new response đều terminal thành công.

## Controlled rollback

Test `HandoffRollbackTests.ControlledRollback_RealProcess_CompletesOnOriginalPublicResponse` chứng minh:

- new Holding phát `Accepted` nhưng không upstream call;
- `WithdrawPending` trả envelope `EverDispatched=false`, ownership revision tăng và request được submit vào old;
- response SSE hoàn tất trên cùng public response ban đầu;
- old upstream calls = 1, new upstream calls = 0, không duplicate;
- handoff kết thúc `Aborted`, không activation commit.

Các unit tests cùng class kiểm tra parked request đã dispatch bị quarantine, stale revision/ABA bị reject, unknown request làm cả batch không được partial replay và admission order được giữ khi merge queue.
