---
description: "Task list for Keeper generational update implementation"
---

# Tasks: Giữ kết nối request qua cập nhật theo generation

**Input**: Design documents from `specs/001-keeper-generational-update/`

**Prerequisites**: `plan.md`, `spec.md`, `research.md`, `data-model.md`, `contracts/`, `quickstart.md`

**Tests**: TDD được áp dụng. Mọi test task ghi “RED” phải được chạy và xác nhận fail vì chức năng chưa có trước implementation tương ứng.

## Format: `[ID] [P?] [Story] Description`

- **[P]**: Có thể chạy song song vì khác file và không phụ thuộc task chưa hoàn tất.
- **[US1/US2/US3]**: User story trong `spec.md`.
- Mọi constrained field được implement theo canonical citation trong `data-model.md`.

---

## Phase 1: Setup (Shared Infrastructure)

- [X] T001 Chạy lại baseline isolated, phân loại handshake mismatch hiện tại và ghi command/exit code/test counts vào `specs/001-keeper-generational-update/baseline.md`.
- [X] T002 Thêm `src/RouterBalancing.Contracts/RouterBalancing.Contracts.csproj` với protobuf generation, gRPC shared types và project entry trong `router-balancing.slnx`.
- [X] T003 Thêm executable projects `src/RouterBalancing.SocketOwner/RouterBalancing.SocketOwner.csproj` và `src/RouterBalancing.Keeper/RouterBalancing.Keeper.csproj`, references trong `router-balancing.slnx` và `router balancing test/router balancing test.csproj`.
- [X] T004 [P] Implement `ClientExchange` trong `src/RouterBalancing.SocketOwner/Requests/ClientExchange.cs` theo `data-model.md`: `Client Exchange.RequestId`, `Client Exchange.GenerationId`, `Client Exchange.OwnershipRevision`, `Client Exchange.InternalAttempt`, `Client Exchange.Endpoint`, `Client Exchange.Body`, `Client Exchange.Priority`, `Client Exchange.AdmissionOrder`, `Client Exchange.IsStream`, `Client Exchange.State`, `Client Exchange.EverDispatched`, `Client Exchange.PublicResponseStarted`, `Client Exchange.ClientKeyId`, `Client Exchange.CreatedAt`.
- [X] T005 [P] Implement `GenerationDescriptor` trong `src/RouterBalancing.SocketOwner/Generations/GenerationDescriptor.cs` theo `data-model.md`: `Generation Descriptor.GenerationId`, `Generation Descriptor.ReleaseId`, `Generation Descriptor.ProtocolVersion`, `Generation Descriptor.ProcessId`, `Generation Descriptor.State`, `Generation Descriptor.PendingCount`, `Generation Descriptor.InFlightCount`, `Generation Descriptor.UnsettledResponseCount`, `Generation Descriptor.SchedulerActivityCount`, `Generation Descriptor.ReadyForIngress`, `Generation Descriptor.DispatchAllowed`.
- [X] T006 [P] Implement `HandoffSession` trong `src/RouterBalancing.SocketOwner/Handoff/HandoffSession.cs` theo `data-model.md`: `Generation Handoff.HandoffId`, `Generation Handoff.HandoffEpoch`, `Generation Handoff.OldGenerationId`, `Generation Handoff.NewGenerationId`, `Generation Handoff.State`, `Generation Handoff.DrainCertificate`, `Generation Handoff.ActivationCommittedAt`, `Generation Handoff.FailureReason`.
- [X] T007 [P] Generate versioned contracts trong `src/RouterBalancing.Contracts/Protos/keeper-request.proto` và `src/RouterBalancing.Contracts/Protos/generation-control.proto` theo `data-model.md`: `Request Message.ProtocolVersion`, `Request Message.RequestId`, `Request Message.GenerationId`, `Request Message.OwnershipRevision`, `Request Message.InternalAttempt`; `Handoff Control Message.ProtocolVersion`, `Handoff Control Message.HandoffId`, `Handoff Control Message.HandoffEpoch`, `Handoff Control Message.GenerationId`, `Handoff Control Message.CommandRevision`; đồng bộ nguồn với `contracts/*.proto`.

---

## Phase 2: Foundational (Blocking Prerequisites)

**⚠️ CRITICAL**: Chưa có single-generation parity thì không bắt đầu user story handoff.

- [X] T008 Tạo throwaway real-process spike trong `scratch/keeper-handoff-spike/` với fake provider và ghi kết quả connection continuity, Holding barrier, cancellation, rollback và >100 requests vào `specs/001-keeper-generational-update/spike-results.md`; xoá spike sau khi ghi bằng chứng.
- [ ] T009 [P] Viết RED contract/compatibility/authorization tests trong `router balancing test/Contracts/KeeperProtocolTests.cs` cho exact-major, additive minor, unknown enum, message limits và mọi unary/streaming RPC authorization.
- [ ] T010 Implement protected bootstrap và named-pipe security trong `src/RouterBalancing.Keeper/Hosting/KeeperBootstrap.cs` cùng `src/RouterBalancing.SocketOwner/Generations/GenerationProcessSupervisor.cs`: current-user pipes, per-generation capability qua stdin, process-start identity và secret-free errors.
- [ ] T011 [P] Viết RED transport tests trong `router balancing test/SocketOwner/KeeperTransportTests.cs` cho response sequence, public cancellation, slow reader, finite buffers và multiple HTTP/2 connections.
- [ ] T012 Implement gRPC host/channel trong `src/RouterBalancing.Keeper/Hosting/KeeperGrpcHost.cs` và `src/RouterBalancing.SocketOwner/Generations/KeeperChannelFactory.cs`, dùng named pipes, finite options và `EnableMultipleHttp2Connections=true`.
- [ ] T013 [P] Viết RED regression tests trong `router balancing test/Engine/ProxyRequestTransportTests.cs` cho `HttpContext` adapter, `EverDispatched` qua park/requeue, early streaming response và non-streaming response thực.
- [ ] T014 Tách request/response abstraction khỏi public `HttpContext` trong `src/RouterBalancing.Core/Engine/ProxyRequest.cs`, `src/RouterBalancing.Core/Engine/ProxyRequestHandler.cs` và `src/RouterBalancing.Core/Engine/DispatcherLoop.cs`; giữ legacy adapter và set `Client Exchange.EverDispatched` tại first dispatch commit.
- [ ] T015 Implement `Accepted`, `ResponseStarted`, `BodyChunk`, `Terminal` mapping trong `src/RouterBalancing.Keeper/Requests/KeeperRequestService.cs` và `src/RouterBalancing.SocketOwner/PublicHttp/PublicResponseMapper.cs`, gồm public early SSE/keepalive sau Accepted và non-streaming không synthetic response.
- [ ] T016 Hoàn thiện single-generation parity trong `src/RouterBalancing.SocketOwner/PublicHttp/PublicRequestEndpoints.cs` và `src/RouterBalancing.Keeper/Requests/KeeperRequestService.cs`: public API/auth/chat/responses/cancel/priority đi qua Owner + một Keeper Active và pass existing integration tests.
- [ ] T017 Thay MAUI `ProxyHost` bridges bằng generation-aware control adapters trong `router-balancing/Services/SocketOwnerProxyHost.cs`, `src/RouterBalancing.SocketOwner/ControlPlane/OwnerControlService.cs` và `router-balancing/MauiProgram.cs`; implement role bootstrap/current-user ACL + DPAPI connection records trong `src/RouterBalancing.SocketOwner/ControlPlane/OwnerRoleBootstrap.cs`; relay trace/monitor/dataset/log và broadcast settings/client-key/provider/proxy/quota invalidation theo `data-model.md` `Observability Snapshot` fields.
- [ ] T018 Tách single-UI/single-SocketOwner/multi-Keeper lifetime trong `src/RouterBalancing.Core/Security/SingleInstanceGuard.cs`, `router-balancing/App.xaml.cs` và `src/RouterBalancing.SocketOwner/Generations/GenerationProcessSupervisor.cs`; tạo lifecycle skeleton `HoldingStandby/Active` trong `src/RouterBalancing.Keeper/Generations/KeeperLifecycle.cs` và production fake-provider/G2 standby fixture trong `router balancing test/Processes/HandoffProcessFixture.cs` để US1 có thể start G2 trước khi implement HoldingIngress.

**Checkpoint**: Một Owner + một Keeper phục vụ bình thường, UI/config/event parity và real-process fixture hoạt động.

---

## Phase 3: User Story 1 - Request hiện hữu được phục vụ trọn vẹn qua cập nhật (Priority: P1) 🎯

**Goal**: Request streaming/non-streaming đã thuộc old generation hoàn tất trên cùng public connection trước khi old retire.

**Independent Test**: G1 có queued, in-flight và finalizing responses; update sang G2 và xác nhận old-first, response integrity và không client retry.

### Tests for User Story 1 (RED trước implementation)

- [ ] T019 [P] [US1] Viết RED real-process tests trong `router balancing test/Processes/HandoffContinuityTests.cs` cho old queued/in-flight/finalizing, cùng public connection IDs, streaming sequence và non-streaming outcome.
- [ ] T020 [P] [US1] Viết RED seal/race tests trong `router balancing test/Handoff/GenerationSealTests.cs` cho retry/requeue, slot exit trước response finalization, stale certificate và execution slot exit trước terminal outcome.

### Implementation for User Story 1

- [ ] T021 [US1] Implement old `CloseIngress → DrainingIngress` tiếp tục dispatch và response finalization tracking trong `src/RouterBalancing.Keeper/Generations/KeeperLifecycle.cs` và `src/RouterBalancing.Keeper/Requests/KeeperRequestService.cs`.
- [ ] T022 [US1] Implement atomic `TrySeal` và drain certificate trong `src/RouterBalancing.Keeper/Generations/KeeperLifecycle.cs` theo `data-model.md`: `Drain Certificate.HandoffId`, `Drain Certificate.HandoffEpoch`, `Drain Certificate.GenerationId`, `Drain Certificate.SealedEpoch`, `Drain Certificate.certificate revision`; certificate chỉ phát khi Q/F/B/response-finalization đều xong.
- [ ] T023 [US1] Implement durable dispatch commit, `Activate(new)` và old retirement trong `src/RouterBalancing.SocketOwner/Handoff/GenerationHandoffCoordinator.cs` cùng `src/RouterBalancing.SocketOwner/Generations/GenerationProcessSupervisor.cs`; missing ack reconcile forward và old chỉ exit sau finalization.

**Checkpoint**: US1 pass real-process continuity tests; old generation không còn bất kỳ work/response dependency nào khi retire.

---

## Phase 4: User Story 2 - Request mới được nhận an toàn trong khoảng chuyển generation (Priority: P1) 🎯

**Goal**: New generation nhận request mới ở Holding, giữ priority/cancel nhưng không dispatch trước old seal + activation commit.

**Independent Test**: G1 còn work trong khi G2 nhận Normal/High/Highest; chứng minh single ownership, old-first, single dispatcher, capacity và controlled rollback.

### Tests for User Story 2 (RED trước implementation)

- [ ] T024 [P] [US2] Viết RED cutover/barrier/capacity tests trong `router balancing test/Handoff/IngressCutoverTests.cs` và `router balancing test/SocketOwner/HoldingCapacityTests.cs` cho admission race, old-first, update song song, 256 requests/256 MiB và request vượt cap.
- [ ] T025 [P] [US2] Viết RED rollback/stale-message tests trong `router balancing test/Handoff/HandoffRollbackTests.cs` cho controlled failure, activation race, `EverDispatched=false`, ABA, unknown-state quarantine và missing activation ack.

### Implementation for User Story 2

- [ ] T026 [US2] Implement atomic ingress assignment và `OpenIngress(new)` trước pointer cutover trong `src/RouterBalancing.SocketOwner/Handoff/GenerationHandoffCoordinator.cs` cùng `src/RouterBalancing.SocketOwner/Requests/ClientExchangeRegistry.cs`; không dùng distributed transaction giả định giữa hai processes.
- [ ] T027 [US2] Implement Holding dispatch fence và capacity trong `src/RouterBalancing.Keeper/Generations/KeeperDispatchGate.cs` cùng `src/RouterBalancing.SocketOwner/Handoff/HoldingCapacityLimiter.cs` theo `data-model.md`: `Holding Capacity.MaxRequests`, `Holding Capacity.MaxBufferedBytes`, `Holding Capacity.MaxMessageBytes`; không reserve execution/upstream side effect và reject retryable trước acceptance.
- [ ] T028 [US2] Implement `WithdrawPending`, ownership revision/ABA fencing, queue merge theo `Client Exchange.AdmissionOrder` và old reactivation trong `src/RouterBalancing.SocketOwner/Handoff/HandoffRollbackService.cs` cùng `src/RouterBalancing.Keeper/Generations/KeeperLifecycle.cs`; unknown state chuyển `RecoveryRequired`.
- [ ] T029 [US2] Implement one-active-handoff/lease observability trong `src/RouterBalancing.SocketOwner/Handoff/GenerationHandoffCoordinator.cs` và `src/RouterBalancing.SocketOwner/ControlPlane/OwnerControlService.cs` theo `data-model.md`: `Observability Snapshot.HandoffId`, `Observability Snapshot.HandoffEpoch`, `Observability Snapshot.State`, `Observability Snapshot.DispatchOwnerGenerationId`, `Observability Snapshot.Old.GenerationId`, `Observability Snapshot.Old.State`, `Observability Snapshot.Old.PendingCount`, `Observability Snapshot.Old.InFlightCount`, `Observability Snapshot.Old.UnsettledResponseCount`, `Observability Snapshot.Old.SchedulerActivityCount`, `Observability Snapshot.New.GenerationId`, `Observability Snapshot.New.State`, `Observability Snapshot.New.PendingCount`, `Observability Snapshot.New.InFlightCount`, `Observability Snapshot.New.HoldingRequestCount`, `Observability Snapshot.New.HoldingBufferedBytes`, `Observability Snapshot.FailureReason`.
- [ ] T030 [US2] Hoàn thiện real-process handoff matrix trong `router balancing test/Processes/HandoffContinuityTests.cs`, ghi fake-provider dispatch counters chứng minh không duplicate/overlap vào `specs/001-keeper-generational-update/handoff-evidence.md`.

**Checkpoint**: US1 + US2 đạt P1 acceptance; có thể demo app/Keeper update với request cũ và mới mà không client retry.

---

## Phase 5: User Story 3 - Request đang chờ vẫn kiểm soát được (Priority: P2)

**Goal**: Cancel/priority/public auth và observability tiếp tục đúng ownership trong Holding, handoff và rollback.

**Independent Test**: Đổi priority/hủy request trước activation, race với cutover/rollback và gọi unauthorized controls; kiểm tra outcome và thứ tự cuối cùng.

### Tests for User Story 3 (RED trước implementation)

- [ ] T031 [P] [US3] Viết RED ownership/cancel/priority tests trong `router balancing test/Handoff/RequestControlOwnershipTests.cs` cho queued cancel, active cancel, priority race và stale generation control.
- [ ] T032 [P] [US3] Viết RED authorization/UI relay tests trong `router balancing test/Contracts/InternalAuthorizationTests.cs` và `router balancing test/SocketOwner/OwnerControlRelayTests.cs` cho unary/streaming authorization, public API-key parity và generation-tagged events.

### Implementation for User Story 3

- [ ] T033 [US3] Implement ownership-aware cancel/priority routing trong `src/RouterBalancing.SocketOwner/Requests/RequestControlRouter.cs` và `src/RouterBalancing.Keeper/Requests/KeeperRequestService.cs`, dùng request ID + generation + ownership revision.
- [ ] T034 [US3] Implement public abort → gRPC cancellation → queue/upstream cancellation trong `src/RouterBalancing.SocketOwner/PublicHttp/PublicRequestEndpoints.cs` và `src/RouterBalancing.Keeper/Requests/KeeperRequestService.cs`, giữ current cancel-vs-dispatch semantics.
- [ ] T035 [US3] Enforce per-RPC authorization, role/owner-epoch validation và secret/capability/body redaction trong `src/RouterBalancing.Keeper/Hosting/KeeperGrpcHost.cs`, `src/RouterBalancing.SocketOwner/ControlPlane/OwnerControlService.cs`, `src/RouterBalancing.SocketOwner/ControlPlane/OwnerRoleBootstrap.cs` và `src/RouterBalancing.Core/Logging/LogService.cs`; test elevated updater không thể gọi Owner control/activate.
- [ ] T036 [US3] Hoàn thiện aggregated UI/config invalidation tests trong `router balancing test/SocketOwner/OwnerControlRelayTests.cs` và `router balancing test/Processes/UiConfigurationParityTests.cs`, gồm trace/monitor/dataset/log và cross-process SQLite WAL behavior.

**Checkpoint**: Mọi request controls và UI behavior hoạt động trước/trong/sau handoff; unauthorized internal calls không mutate state.

---

## Phase 6: Polish, Packaging & Cross-Cutting Concerns

- [ ] T037 Implement self-contained App/Keeper bundle manifest và immutable publish layout trong `scripts/publish-generation.ps1`, `router-balancing/router-balancing.csproj` và `src/RouterBalancing.Keeper/RouterBalancing.Keeper.csproj`.
- [ ] T038 Implement updater reverify + unique same-volume staging + safe extraction/final rename trong `RouterBalancing.Updater/Program.cs`, `RouterBalancing.Updater/UpdateStager.cs` và `RouterBalancing.Updater/GenerationPackageValidator.cs`; thêm unelevated update broker và Owner revalidation trong `src/RouterBalancing.SocketOwner/Generations/GenerationPackageInspector.cs`, cấm elevated updater gọi Owner control/activate/launch generation.
- [ ] T039 Implement stable launcher/startup và registered process/job lifetime trong `router-balancing/Platforms/Windows/StartupRegistration.cs`, `src/RouterBalancing.SocketOwner/Generations/GenerationProcessSupervisor.cs` và `src/RouterBalancing.Core/Providers/WindowsProcessJob.cs`; normal flow không gọi `AppDirProcessKiller`.
- [ ] T040 Implement manifest/journal reconciliation, deferred quarantine cleanup và expand-only schema gate trong `RouterBalancing.Updater/GenerationInstallJournal.cs`, `src/RouterBalancing.SocketOwner/Handoff/HandoffJournal.cs` và `src/RouterBalancing.Core/Storage/DbInitializer.cs`.
- [ ] T041 Xoá surrogate restore khỏi new handoff path trong `src/RouterBalancing.Core/Update/UpdateCoordinator.cs`, `src/RouterBalancing.Core/Server/ProxyHost.cs` và `src/RouterBalancing.Core/Update/QueueSnapshotRestorer.cs`; giữ legacy-only behavior được cô lập cho bridge migration.
- [ ] T042 Implement bridge/migration validation trong `RouterBalancing.Updater/LegacyMigrationCoordinator.cs` và `router balancing test/Update/LegacyGenerationMigrationTests.cs`, gồm stable launcher, failure trước activation và offline legacy rollback.
- [ ] T043 Chạy toàn bộ verification matrix trong `specs/001-keeper-generational-update/quickstart.md`, lưu command/exit codes/test counts/connection IDs/dispatch counters/package hashes vào `specs/001-keeper-generational-update/verification.md`.
- [ ] T044 [P] Rà soát consistency/security/documentation và cập nhật `specs/001-keeper-generational-update/spec.md`, `plan.md`, `quickstart.md` cùng `UBIQUITOUS_LANGUAGE.md` nếu có thuật ngữ thay đổi; chạy review độc lập trước khi báo hoàn thành.

---

## Dependencies & Execution Order

### Phase Dependencies

- **Setup (Phase 1)** → **Foundational (Phase 2)** → **US1 (Phase 3)** → **US2 (Phase 4)** → **US3 (Phase 5)** → **Polish (Phase 6)**.
- US1 và US2 cùng P1 nhưng không chạy song song implementation vì dùng chung handoff coordinator/lifecycle; US2 cần seal/activate của US1 để mở dispatch an toàn.
- US3 dùng request ownership và hai generations từ US2; tests có thể viết sớm nhưng implementation đợi US2.
- Packaging chỉ bắt đầu sau khi in-process/real-process handoff semantics ổn định.

### User Story Dependencies

- **US1**: Độc lập test được với một old generation không có new ingress; phụ thuộc single-generation parity.
- **US2**: Phụ thuộc seal/activation của US1 để new generation có thể chuyển từ Holding sang Active an toàn.
- **US3**: Phụ thuộc ownership registry và Holding generation của US2; không đổi public behavior ngoài update.

### Parallel Opportunities

- **T004–T007**: models/contracts khác file.
- **T009, T011, T013**: RED test suites độc lập.
- **T019/T020, T024/T025, T031/T032**: story test suites khác file, viết trước implementation.
- **T044**: documentation review có thể chuẩn bị song song với verification nhưng chỉ hoàn tất sau kết quả cuối.

### Parallel Example: User Story 2

```text
Task T024: RED cutover/barrier/capacity tests
Task T025: RED rollback/stale-message tests
```

Sau đó implement theo chuỗi T026 → T027 → T028 → T029 → T030, không song song hóa cùng handoff coordinator.

---

## Implementation Strategy

### MVP an toàn

**Setup + Foundational + US1 + US2** là MVP có thể demo/release cho P1. Không release chỉ US1 vì request mới trong update vẫn chưa có đầy đủ ingress ownership/capacity/rollback.

1. Xác lập baseline và spike bằng chứng.
2. Đạt single-generation parity trước khi đổi update flow.
3. Hoàn tất old continuity (US1), rồi new Holding/cutover/rollback (US2).
4. Chạy P1 real-process matrix trước khi thêm US3/packaging.

### Incremental Delivery

1. Contracts + transport + engine parity.
2. Single Owner/Keeper production parity.
3. Old-generation continuity.
4. New-generation Holding và old-first handoff.
5. Ownership controls/UI parity.
6. Immutable packaging và bridge migration.
7. Full quickstart + independent review + `/speckit.converge`.

## Notes

- Không dùng `DrainGate` freeze-dispatch hiện tại làm old drain; old phải tiếp tục dispatch tới quiescent.
- Không replay request chỉ vì nó đang queue-resident; phải có `EverDispatched=false`.
- Không có hai dispatch owners, ba generations hoặc hai active handoffs.
- Sau activation commit không automatic rollback; missing ack không được suy ra chưa commit.
- Mỗi task/logical group commit nhỏ theo conventional commit; không báo hoàn thành nếu verification chưa có bằng chứng.
