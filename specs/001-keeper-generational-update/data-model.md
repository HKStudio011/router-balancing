# Data Model: Keeper Generational Update

## 1. Client Exchange

Bản ghi do Socket Owner giữ cho mỗi public request. Đây là dữ liệu ghép kết nối và fencing, không phải nguồn quyết định thứ tự dispatch.

| Field | Type | Quy tắc |
|---|---|---|
| `RequestId` | string | Duy nhất trong tập request đang sống trên mọi generation; giữ nguyên khi chuyển lại một request Pending. |
| `GenerationId` | GUID | Generation đang sở hữu request; chỉ đổi ở transition reassign hợp lệ. |
| `OwnershipRevision` | uint64 | Tăng mỗi lần ownership đổi, kể cả quay lại generation cũ; chống ABA/stale message. |
| `InternalAttempt` | uint | Tăng sau mỗi lần gửi tới Keeper; phân biệt response/message trễ của attempt trước. |
| `Endpoint` | enum | `Chat` hoặc `Responses`. |
| `Body` | byte[] | Nội dung đã buffer để forward/replay khi và chỉ khi đủ điều kiện rollback. |
| `Priority` | enum | Giá trị public hiện tại; thay đổi được forward tới generation sở hữu. |
| `AdmissionOrder` | uint64 | Giữ thứ tự khi rollback merge queue; không reset khi reassign. |
| `IsStream` | bool? | `null` cho tới khi Keeper validate; không tự suy ra khác với engine. |
| `State` | enum | `Submitting`, `Pending`, `InFlight`, `Finalizing`, `Transferring`, `Completed`, `Failed`, `Cancelled`. |
| `EverDispatched` | bool | Chỉ đổi `false → true` tại first dispatch commit; không reset khi park/requeue/reassign. |
| `PublicResponseStarted` | bool | Xác định response public đã commit chưa; replay không được đổi protocol/status sau commit. |
| `ClientKeyId` | long? | Metadata đã xác thực nếu có; không chứa plaintext secret. |
| `CreatedAt` | DateTimeOffset | Dùng chẩn đoán độ tuổi request; không đổi khi reassign. |

### State transitions

```text
Submitting ──accepted──► Pending ──first dispatch commit + EverDispatched=true──► InFlight
    │                     │                                                    │
    │                     │                                                    └─► Finalizing ─► Terminal
    │                     │                                                     ↘ park/requeue trong cùng generation
    │                     ├─client cancel──► Cancelled
    │                     │
    │                     └─eligible rollback──► Transferring ─► Submitting
    └─validation failure──► Failed
```

### Invariants

- Rollback chỉ được phép khi `State = Pending`, `EverDispatched = false`, ownership revision được xác nhận và source generation đã bị fence.
- Queue-resident không đồng nghĩa chưa dispatch: request đã park/requeue vẫn có `EverDispatched = true` và không được replay.
- Một request có tối đa một `(GenerationId, OwnershipRevision, InternalAttempt)` đang hoạt động.
- `Transferring` không dispatchable ở cả source lẫn target; target enqueue phải deduplicate bằng `RequestId + OwnershipRevision`.
- Body và registry entry chỉ bị xoá sau terminal outcome hoặc khi client hủy và không còn writer.
- Socket Owner không tự sắp xếp priority queue; Keeper sở hữu request quyết định thứ tự dispatch.

## 2. Generation Descriptor

| Field | Type | Quy tắc |
|---|---|---|
| `GenerationId` | GUID | Runtime identity duy nhất cho mỗi activation attempt; retry cùng bits cũng dùng GUID mới. |
| `ReleaseId` | string | Version + RID + package hash của immutable payload. |
| `ProtocolVersion` | semantic version | Exact major compatibility; additive minor được negotiate. |
| `ProcessId` | int | Quản lý lifetime; không dùng PID một mình làm danh tính message. |
| `State` | enum | `Starting`, `HoldingStandby`, `HoldingIngress`, `Active`, `DrainingIngress`, `Sealed`, `Retired`, `Faulted`. |
| `PendingCount` | int | Accepted/queued work, gồm parked request dù đã dispatch trước đó. |
| `InFlightCount` | int | Dispatched work chưa tới terminal; không thay thế response finalization count. |
| `UnsettledResponseCount` | int | Response/terminal outcome còn phụ thuộc generation. |
| `SchedulerActivityCount` | int | Dispatch preparation, slot reservation, retry/requeue đang diễn ra. |
| `ReadyForIngress` | bool | Health + protocol + storage/config checks đều đạt. |
| `DispatchAllowed` | bool | Chỉ true khi generation là dispatch owner duy nhất. |

### Quiescence và drain certificate

Một generation chỉ được `Sealed` tại serialized quiescent point khi:

```text
PendingCount == 0
AND InFlightCount == 0
AND UnsettledResponseCount == 0
AND SchedulerActivityCount == 0
AND admission đã đóng
AND dispatch/retry/requeue đã đóng
```

Drain certificate gồm tối thiểu `HandoffId + GenerationId + SealedEpoch + certificate revision`. Nó idempotent và không bị thu hồi bởi queue/log message trễ.

### Generation states

```text
New: Starting → HoldingStandby → HoldingIngress → Active
Old: Active → DrainingIngress → Sealed → Retired

Pre-activation:
Holding* → Faulted/RollingBack
DrainingIngress → Active              ; nếu rollback thắng trước seal/commit
Sealed → Active                      ; chỉ khi rollback atomically regrant dispatch trước commit
```

- `HoldingIngress`: nhận/validate/enqueue/cancel/đổi priority nhưng không reserve slot hoặc tạo upstream side effect.
- `DrainingIngress`: không nhận request mới nhưng dispatcher vẫn chạy queue hiện có.
- `Sealed`: quiescent, không thể tạo lại work; resources được giữ tới khi activation/rollback có kết luận.
- `Retired`: không còn request, dispatch authority, response writer hoặc callback bắt buộc.

## 3. Generation Handoff

| Field | Type | Quy tắc |
|---|---|---|
| `HandoffId` | GUID | Danh tính một phiên update/handoff. |
| `HandoffEpoch` | uint64 | Fence control message từ handoff cũ. |
| `OldGenerationId` | GUID | Dispatch owner hiện tại. |
| `NewGenerationId` | GUID | Generation dự kiến nhận ingress rồi quyền dispatch. |
| `State` | enum | `Preparing`, `Ready`, `DrainingOld`, `Activating`, `Completing`, `Committed`, `RollingBack`, `Aborted`, `RecoveryRequired`, `Faulted`. |
| `DrainCertificate` | object? | Chỉ hợp lệ khi old đã `Sealed` cho đúng handoff/epoch. |
| `ActivationCommittedAt` | DateTimeOffset? | Commit point; sau đó không dùng rollback Pending thông thường. |
| `FailureReason` | string? | Không chứa secret/body/API key. |

### Transition order

```text
Preparing → Ready → DrainingOld → Activating → Completing → Committed
              │           │              │
              │           │              └─► Committed nếu activation ack trễ nhưng commit đã xảy ra
              │           └─► RollingBack (chỉ nếu rollback thắng commit race)
              └─► Aborted
```

1. `Ready`: new đã validated nhưng chưa nhận ingress; old vẫn `Active`.
2. `DrainingOld`: ingress đổi atomically sang new; dispatch owner vẫn old.
3. `Activating`: old đã `Sealed`; new được kiểm tra readiness lần cuối nhưng chưa dispatch.
4. `Completing`: dispatch owner đổi atomically sang new; old chỉ còn cleanup.
5. `Committed`: new active ổn định, old có thể retire; cleanup failure không mở lại rollback.

- Có tối đa một handoff đang diễn ra và tối đa hai serving generation chưa retire.
- Rollback và activation commit có một linearization winner; missing activation acknowledgement không tự đồng nghĩa rollback.
- Sau activation commit, recovery đi forward với new hoặc một forward handoff mới; không replay về old.
- Nếu không chứng minh được request/dispatch state, chuyển `RecoveryRequired`, không speculative replay.

## 4. Request Message và Handoff Control Message

### Request-scoped message

```text
ProtocolVersion
RequestId
GenerationId
OwnershipRevision
InternalAttempt
```

### Handoff-control message

```text
ProtocolVersion
HandoffId
HandoffEpoch
GenerationId
CommandRevision
```

- Message trùng phải idempotent hoặc bị reject.
- Message từ generation/ownership revision/handoff cũ không được mutate authoritative state.
- Terminal outcome và stream sequence phải idempotent/ordered; stale terminal không mở lại request.

## 5. Holding Capacity

| Field | Giá trị mặc định | Quy tắc |
|---|---|---|
| `Holding Capacity.MaxRequests` | 256 | Tổng request được chấp nhận trong generation Holding; request tiếp theo bị từ chối trước acceptance. |
| `Holding Capacity.MaxBufferedBytes` | 256 MiB | Tổng public request bodies Socket Owner giữ cho generation Holding. |
| `Holding Capacity.MaxMessageBytes` | 32 MiB | Giới hạn hữu hạn cho mỗi gRPC message/envelope; không cho phép unlimited. |

Khi một ngưỡng đạt giới hạn:

- Socket Owner từ chối request mới trước acceptance bằng lỗi retryable.
- Request/connection đã nhận không bị đóng.
- Không được mở dispatch sớm để giải phóng capacity.
- Counter và rejection reason được đưa vào observability snapshot nhưng không chứa body/secret.

## 6. Observability Snapshot

```text
HandoffId, HandoffEpoch, State, DispatchOwnerGenerationId,
Old: GenerationId, State, PendingCount, InFlightCount,
     UnsettledResponseCount, SchedulerActivityCount,
New: GenerationId, State, PendingCount, InFlightCount,
     HoldingRequestCount, HoldingBufferedBytes,
FailureReason?
```

Test oracle phải chứng minh:

1. Không có execution mới của new trước activation commit sau drain certificate.
2. Không có execution mới của old sau seal hoặc activation commit.
3. Không có hai generation đồng thời có `DispatchAllowed=true`.
4. Không có request nào bị reassign khi `EverDispatched=true` hoặc state không xác định.
5. Response cũ đã finalize trước khi old retire.
