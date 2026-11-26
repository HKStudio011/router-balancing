# Implementation Plan: Giữ kết nối request qua cập nhật theo generation

**Branch**: `feat/keeper-generational-update` | **Date**: 2026-11-26 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `specs/001-keeper-generational-update/spec.md`

## Summary

Tách public connection ownership khỏi request execution bằng một **Socket Owner** ổn định. Mỗi **Keeper generation** sở hữu priority queue và execution engine của request được gán. Khi update, new Keeper start ở `Holding`, nhận request mới nhưng không dispatch; old Keeper tiếp tục drain toàn bộ queue/execution/response finalization. Sau khi old được `Sealed` tại quiescent point, Socket Owner đổi dispatch lease cho new rồi mới retire old.

Internal transport dùng **gRPC over Windows named pipes**. Updater dùng immutable versioned generation directories và chỉ stage/validate bits; Socket Owner là authority cho ingress, dispatch activation và rollback. MAUI UI trở thành control plane qua Socket Owner relay, không còn sở hữu public Kestrel listener hoặc lifetime Keeper.

## Technical Context

**Language/Version**: C# / .NET 10; `Nullable=enable`, `ImplicitUsings=enable`.

**Primary Dependencies**: ASP.NET Core/Kestrel, `Grpc.AspNetCore`, `Grpc.Net.Client`, protobuf, .NET MAUI Blazor Hybrid, EF Core SQLite, existing RouterBalancing.Core, xUnit v3 + Microsoft Testing Platform.

**Storage**: Existing SQLite `%AppData%/router-balancing` cho settings/providers/logs; in-memory ClientExchange registry cho planned handoff; JSON deployment/handoff journal; immutable generation directories; không restore request bằng surrogate context.

**Testing**: xUnit unit/model/contract tests, TestServer cho public protocol parity, real OS process integration cho connection continuity, fake provider cho dispatch/response control, updater/layout fault injection.

**Target Platform**: Windows desktop x64, Windows 10 17763+; zero-disconnect cho planned app/Keeper updates sau khi architecture mới đã được cài.

**Project Type**: Desktop app + stable local connection broker + replaceable headless workers + updater.

**Performance Goals**: Không thêm throughput SLO; giữ keepalive 5 giây; không có update-caused duplicate execution; bounded Holding memory/transport queues; không phá existing request latency ngoài một local IPC hop được benchmark.

**Constraints**: Tối đa một dispatch generation và một active handoff; tối đa hai non-retired generations; 256 Holding requests và 256 MiB public request bodies; gRPC message tối đa 32 MiB; current public body limits; same-user/elevation named pipes + per-generation capability; không replay unknown/dispatched work.

**Scale/Scope**: Một Socket Owner, một MAUI UI, một hoặc hai Keepers trong handoff; >100 queued requests được test; streaming + non-streaming; app/Keeper update, controlled pre-activation rollback và side-by-side packaging.

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

`.specify/memory/constitution.md` mới là template chưa ratified nên chưa có project-specific constitutional gates. Áp dụng gates bắt buộc từ `AGENTS.md`:

- **PASS — Single source of truth:** Spec Kit giữ spec/plan/tasks; không tạo Superpowers plan song song.
- **PASS — Testable architecture:** Queue/dispatch/handoff/lease/rollback có model tests; process continuity và packaging có real integration tests; TDD RED trước production changes.
- **PASS — Security:** Không log secret/capability/body; public auth không bị bypass; internal peer authentication + per-operation authorization; updater reverify package và không broad-kill processes.
- **PASS — Nullable & error handling:** Contracts có explicit terminal/stale/unknown outcomes; unknown state fail closed, không nuốt exception hoặc speculative replay.
- **PASS — Scope control:** Socket Owner update, crash exactly-once, client timeout, breaking schema và first legacy migration không bị hứa vượt khả năng.
- **PASS — Documentation:** Tài liệu tiếng Việt, contract identifiers/code English; không thêm UI mới ngoài existing observability/update surfaces nên `frontend-design` không áp dụng ở phase này.

**Post-design re-check:** PASS với complexity được ghi ở cuối plan; không có unjustified gate violation.

## Project Structure

### Documentation (this feature)

```text
specs/001-keeper-generational-update/
├── spec.md
├── plan.md
├── research.md
├── data-model.md
├── quickstart.md
├── checklists/
│   └── requirements.md
├── contracts/
│   ├── keeper-request.proto
│   ├── generation-control.proto
│   └── control-plane.md
└── tasks.md             # /speckit.tasks — chưa tạo ở plan phase
```

### Source Code (repository root)

```text
src/
├── RouterBalancing.Contracts/        # Proto/DTO versioned; không reference Core/engine
│   ├── Protos/
│   ├── Requests/
│   └── Generations/
├── RouterBalancing.SocketOwner/     # Stable public Kestrel host
│   ├── PublicHttp/                  # Public endpoints + SSE keepalive + auth forwarding
│   ├── Requests/                    # ClientExchange registry, buffering, cancellation
│   ├── Generations/                 # Process/channel supervisors, gates, sealing
│   ├── Handoff/                     # Ingress/dispatch lease, activation, rollback
│   └── ControlPlane/                # UI/updater relay + observability aggregation
├── RouterBalancing.Keeper/          # Headless executable cho mỗi generation
│   ├── Hosting/                     # Named-pipe Kestrel/gRPC + bootstrap
│   ├── Requests/                    # Execute adapter → existing queue/engine
│   └── Generations/                 # Holding/drain/seal/activate gates
└── RouterBalancing.Core/
    ├── Engine/                      # Queue/dispatcher + transport-neutral request context
    ├── Server/                      # Shared pipeline; legacy adapter chỉ trong migration
    └── Update/                      # Snapshot path legacy-only; xoá khỏi new handoff

router-balancing/                    # MAUI UI/control plane; không public listener
RouterBalancing.Updater/             # Package verify/stage/layout; không dispatch authority
router balancing test/
├── Contracts/                       # Proto compatibility + authorization + limits
├── Handoff/                         # State machine/model/race/property tests
├── SocketOwner/                     # Registry, SSE, non-streaming, backpressure
├── Keeper/                          # Holding/drain/seal + response finalization
├── Processes/                       # Real process continuity/fault injection
└── Update/                          # Immutable layout, migration, cleanup tests
```

**Structure Decision:** Ba project mới là ranh giới deployment/security/versioning, không phải organizational layering. `Contracts` để stable Owner và version-skewed Keepers dùng chung; `SocketOwner` phải độc lập Core churn; `Keeper` là executable side-by-side. Engine vẫn tái sử dụng tối đa `RouterBalancing.Core` thay vì viết lại balancer.

## Implementation Phases

### Phase 0 — Throwaway real-process spike

1. Tạo Socket Owner và Keeper tối thiểu ngoài production path, dùng named-pipe gRPC và fake provider.
2. Chứng minh cùng public connections sống qua G1 → G2 cho streaming/non-streaming.
3. Chứng minh Holding dispatch=0, seal trước activation, old response finalize trước retirement.
4. Chứng minh queued/active cancellation, pre-activation rollback, protocol rejection, >100 Holding requests và bounded slow-reader behavior.
5. Ghi kết quả vào `quickstart.md`; bỏ spike, không promote trực tiếp thành production code.

### Phase 1 — Versioned contracts và transport-neutral engine

1. Add `RouterBalancing.Contracts` và generated protobuf types; exact-major handshake và additive capabilities.
2. Tách `ProxyRequest`/handler/dispatcher khỏi hard dependency vào public `HttpContext` bằng request/response abstraction; giữ `HttpContext` adapter cho regression tests và legacy migration.
3. Implement response frames `Accepted`, `ResponseStarted`, `BodyChunk`, `Terminal`; sequence + request/generation/ownership revision trên mọi frame.
4. Socket Owner tạo public early SSE headers/keepalive sau `Accepted`; non-streaming không synthetic response.
5. Thêm `EverDispatched` tại first dispatch commit, giữ nguyên qua park/requeue. Existing retry/failover vẫn thuộc cùng request.
6. Public client credential validation vẫn chạy trong Keeper; tests chứng minh internal IPC không bypass auth.

### Phase 2 — Single-generation production parity

1. Add headless `RouterBalancing.Keeper` host chạy existing provider/queue/retry engine trên named-pipe gRPC.
2. Add stable `RouterBalancing.SocketOwner` public host và ClientExchange registry; route mọi public request/control tới một Keeper Active.
3. Implement backpressure/cancellation, finite message/pipe buffers và Holding-independent public keepalive.
4. Thay MAUI `ProxyHost` bridges bằng Owner control adapters; aggregate trace/monitor/dataset/log/config events theo generation. Owner phát hành role connection records trong runtime directory có current-user ACL, secret fields bảo vệ bằng DPAPI CurrentUser và rotate theo owner epoch.
5. Broadcast settings/client-key/provider/proxy/quota invalidation tới live Keepers; giữ SQLite migration owner duy nhất và test cross-process WAL writers.
6. Tách single-instance rules thành single-UI + single-SocketOwner, cho phép Keeper generations sau này.
7. Chạy toàn bộ existing request/API/UI regression trước khi bật two-generation handoff. Chỉ sau parity mới bỏ public listener cũ.

### Phase 3 — Two-generation handoff

1. Implement `GenerationManager` và handoff states `Preparing → Ready → DrainingOld → Activating → Committed`.
2. Atomic ingress cutover tại Socket Owner registry; old `DrainingIngress` tiếp tục dispatch, new `HoldingIngress` không reserve slot hoặc tạo upstream side effect.
3. Implement `TrySeal` atomic tại quiescent point Q/F/B/response-finalization = 0; drain certificate có handoff/epoch/revision.
4. Durable dispatch commit trước `Activate(new)`; old sealed trước commit nên không có double dispatch. Missing activation ack được reconcile forward, không auto rollback.
5. Implement pre-activation `WithdrawPending`, ownership revision/ABA fencing, queue merge theo admission order và reactivation của old nếu còn capable.
6. Enforce một active handoff, hai generations tối đa, 256 requests/256 MiB Holding cap và retryable rejection.
7. Route cancel/priority/response bằng request ownership, không theo active generation; stale message không mutate state.
8. Xoá queue snapshot/surrogate restore khỏi new update path; giữ code legacy chỉ trong bridge nếu cần.

### Phase 4 — Immutable packaging và process lifetime

1. Publish App/Keeper self-contained vào `Generations/<release-id>` với `bundle.json`, hashes, RID, protocol range và entry points.
2. Updater chạy từ shadow/versioned path, reverify signature/hash, extract vào unique same-volume staging, chống traversal/reparse-point, rồi atomic directory rename. Update thông thường chạy unelevated; nếu cần elevation, elevated updater chỉ ghi staging/metadata và một unelevated update broker gọi prepare.
3. Socket Owner độc lập revalidate signature/hash/manifest/final path rồi start new unelevated với runtime GUID mới, protected stdin bootstrap và per-generation named pipe/capability. Elevated updater không gọi Owner control, activate hoặc launch generation.
4. Không gọi `AppDirProcessKiller` trong normal generational flow; cleanup theo registered process identity/handles và defer deletion.
5. Mỗi generation có helper job riêng nếu áp dụng; Socket Owner không thuộc UI/Keeper/updater kill-on-close job. Keeper sống khi UI exit cho tới khi retired.
6. Stable launcher/startup registration trỏ root launcher; UI swap độc lập với Keeper handoff.
7. Giữ current/previous/draining payloads, startup reconciliation cho journal/manifest partial failure và cleanup quarantine.
8. Expand-only backward-compatible schema trong handoff; breaking schema/SocketOwner protocol major dùng maintenance flow.

### Phase 5 — Rollout từ legacy

1. **Bridge release N:** giữ flat layout/restart, ship migration-aware updater.
2. **Migration release N+1:** cài layout mới ngoài legacy appDir, cho phép planned disconnection cuối cùng, start Owner + first Keeper, repoint stable launcher, giữ legacy offline rollback.
3. **Release N+2 trở đi:** bật zero-disconnect generational update.
4. Không báo SC-001 cho lần migration đầu; test bằng actual released legacy binaries trước khi release.

## Verification Strategy

### Unit/model/contract

- Generation state transitions, single handoff/dispatch lease, seal-before-activation và commit/rollback race.
- `EverDispatched` qua first dispatch, park/requeue, rollback; unknown state luôn quarantine.
- Admission racing ingress cutover, stale generation/ownership/handoff messages và ABA.
- Holding capacity, request/byte limits, >100 streams, slow reader và bounded buffers.
- Proto major/minor compatibility, reserved fields, unknown enum/default handling và per-RPC authorization.

### Real process integration

- Cùng public connection IDs cho streaming/non-streaming qua app và Keeper updates; không client retry.
- Old có queued + in-flight + finalizing responses; new có Normal/High/Highest; old-first được chứng minh bằng fake provider counters.
- Không execution mới của new trước commit; không execution mới của old sau seal/commit; provider/account limits không nhân đôi.
- Public cancel → internal cancellation → upstream cancellation; queued Holding cancel không upstream attempt.
- Controlled new failure trước ingress, sau Holding, trước/sau seal và tại activation commit; unknown crash state không replay.
- Old stall giữ new Holding; capacity rejection không đóng request đã nhận.
- UI exit/updater exit không ảnh hưởng Owner hoặc draining Keepers.

### Packaging/security/regression

- Hash old payload không đổi khi stage/start/activate/cleanup new; hai self-contained generations chạy cùng lúc.
- Corrupt package, traversal, wrong RID, incompatible protocol, duplicate release ID, disk full, cross-volume staging đều để old nguyên vẹn.
- Missing/wrong capabilities và different OS principal bị deny; secret/capability không xuất hiện trong logs/command lines.
- Current public API/auth/cancel/priority/stream/non-stream/retry/failover và UI realtime tests phải xanh.
- Actual legacy bridge/migration test; update kế tiếp mới là zero-disconnect acceptance test.

### Build/test gates

- `dotnet build router-balancing/router-balancing.csproj -f net10.0-windows10.0.19041.0 --nologo -v q`
- `dotnet test "router balancing test/router balancing test.csproj" --nologo`
- Real-process handoff suite và packaging suite trong `quickstart.md`.

**Baseline note:** Lần baseline đầu trong worktree dừng trước test cases bằng Microsoft Testing Platform handshake mismatch (exit 1). Cần rerun isolated và phân biệt runner collision/environment issue trước implementation; không coi đây là test pass hoặc product test failure.

## Complexity Tracking

| Complexity | Why Needed | Simpler Alternative Rejected Because |
|---|---|---|
| Ba project mới: Contracts + SocketOwner + Keeper | Stable process phải tách Core churn; Keeper phải chạy side-by-side; contract cần version độc lập | Một project/process không thể giữ public connections khi process cũ exit hoặc nạp hai payload độc lập |
| gRPC + named pipes thay loopback HTTP | Cần typed versioned streaming, cancellation, flow control và Windows peer ACL | HTTP chỉ là transport; vẫn phải tự xây framing/auth/version/multiplexing. Custom pipes tái hiện HTTP/2 |
| Sealed quiescent certificate thay poll counters | Queue/execution có thể repopulate do retry/requeue; slot exit không đồng nghĩa response finalized | Hai counter độc lập có race và có thể replay parked request |
| Real process test fixtures | TestServer không chứng minh OS process/socket lifetime, pipe ACL, package locks hay updater exit | In-process tests vẫn cần cho unit nhưng không đủ acceptance |
| Immutable payloads + bridge release | Old updater không thể tự đổi behavior và running payload không thể overwrite side-by-side | In-place update/exempt filename vẫn overwrite old Keeper và có kill nhầm |
| Socket Owner relay cho UI/events | Hai generations cần một aggregated control surface và ownership-aware routing | UI nối trực tiếp từng generation dễ route nhầm, nhân đôi aggregation và phá current singleton assumptions |
