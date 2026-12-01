# Verification — Keeper Generational Update

Ngày chạy: 2026-11-29. Worktree: `feat/keeper-generational-update`.

## Build và full regression

| Command | Exit | Kết quả |
|---|---:|---|
| `dotnet build router-balancing/router-balancing.csproj -f net10.0-windows10.0.19041.0 --nologo -v q` | 0 | 0 warnings, 0 errors |
| `dotnet build src/RouterBalancing.Keeper/RouterBalancing.Keeper.csproj --nologo -v q` | 0 | 0 warnings, 0 errors |
| `dotnet build src/RouterBalancing.SocketOwner/RouterBalancing.SocketOwner.csproj --nologo -v q` | 0 | 0 warnings, 0 errors |
| `dotnet build RouterBalancing.Updater/RouterBalancing.Updater.csproj --nologo -v q` | 0 | 0 warnings, 0 errors |
| `dotnet "router balancing test/bin/Debug/net10.0/router balancing test.dll"` | 0 | **1742 passed, 0 failed, 2 explicit skips** (1m05s) |

Direct Microsoft Testing Platform runner được dùng vì `dotnet test` orchestration có handshake mismatch đã ghi ở baseline. Hai full runs trung gian bị resource starvation từ public 256-stream test; test được thiết kế lại ở đúng Keeper transport boundary. Run cuối 1742/1742 là kết quả được chấp nhận. Hai explicit tests được chạy riêng theo mục đích của chúng.

## Focused acceptance evidence

| Suite | Kết quả | Oracle chính |
|---|---:|---|
| `HandoffContinuityTests` | 2/2 | old stream + old queued hoàn tất trước new dispatch; cùng public connection |
| `HandoffRollbackTests` | 10/10 | withdrawn request quay về old trên cùng response; ABA/unknown/dispatched không replay |
| `GenerationSealTests` | 3/3 | response finalization gate, queued-work gate, missing activation ack reconcile forward |
| `IngressCutoverTests` | 2/2 | single handoff, old-first barrier và observability counters |
| `RequestControlOwnershipTests` | 4/4 | Holding cancel/priority, stale owner, active public abort |
| `InternalAuthorizationTests` | 5/5 | unary/streaming capability, generation/role policy, log redaction |
| `OwnerControlRelayTests` + `UiConfigurationParityTests` | 3/3 | aggregate queue/status, generation-tagged events, SQLite WAL writers |
| `HoldingCapacityTests` | 5/5 | 256 queued requests, request 257/byte caps, public `503 + Retry-After` ở cap=2 |
| `GenerationPackageTests` | 10/10 | manifest/hash/signature, traversal/symlink, immutable rename, journal, schema gate, broker |
| `GenerationLifetimeTests` | 2/2 | stable launcher, registered process identity, unrelated process không bị kill |
| `LegacyGenerationMigrationTests` | 3/3 | start-before-repoint, pre-activation failure, offline launcher rollback |
| `QueueSnapshotRestorerTests` | 10/10 | legacy-only restore vẫn giữ behavior cũ |

### Connection identity

Continuity test được chạy với `RB_HANDOFF_EVIDENCE` và ghi file `continuity.json`:

```json
{"oldConnection":"0HNQE25M8H5GB","afterConnection":"0HNQE25M8H5GB","oldUpstreamCalls":2,"newUpstreamCalls":1}
```

Cùng một Kestrel `X-Connection-Id` tồn tại trước/sau handoff; không client retry. Full matrix khác ghi old=2, new=2, distinct request IDs=4 và `MaxActive=1` giữa hai fake upstreams.

### Holding capacity

- 256 `Execute` calls được Keeper accept thật và `GenerationStatus.PendingCount == 256`; `newUpstream.Calls == 0`.
- Limiter unit test reject request 257 và phần body vượt tổng 256 MiB; mỗi message tối đa 32 MiB.
- Public admission với cap=2 reject request thứ ba bằng `503 + Retry-After` và hai request đã nhận không bị đóng/dispatch sớm.
- Public 256-stream test không được dùng làm evidence cuối vì nó đo giới hạn client/server sockets và gây starvation; không được tính là pass.

### Activation/recovery journal

`MissingActivationAck_ReconcilesForwardFromCommittedJournal` dùng server interceptor: Keeper đổi Active rồi làm mất ack. Owner đã ghi commit trước RPC, đọc `GetStatus(new)` và hoàn tất `Committed`; không reactivate/replay old.

## Packaged process handoff smoke

Command:

```powershell
dotnet "router balancing test/bin/Debug/net10.0/router balancing test.dll" --explicit on --filter-method "router_balancing_test.Update.PackagedOwnerSmokeTests.PackagedOwner_UpdatesToNewGenerationAndUiDetachKeepsOwnerAlive"
```

Kết quả: **1/1 passed** (1m35s). Test publish App/Keeper/Owner self-contained với `UseMonoRuntime=false`, sign release A/B, start real Owner/Keeper processes trên temporary data directory, gọi authenticated MAUI client, chạy Updater prepare release B và chờ `Committed`. Dispatch owner đổi, Owner vẫn sống sau handoff và sau MAUI detach. Không dùng production AppData hoặc provider quota.

## Package smoke và hashes

Publish script chạy hai lần với release IDs `smoke-a` và `smoke-b` từ pre-published test payloads. Hash của `smoke-a` trước và sau khi stage `smoke-b` không đổi:

| File | SHA-256 trước = sau |
|---|---|
| `App/router-balancing.exe` | `12BB0AC7918717F34179751D007E9CE4D4DC3D7C58E51B0D9060CDEFA67EF11E` |
| `Keeper/RouterBalancing.Keeper.exe` | `7C0252193848FCB44EEDC9BD23265F9423149DC08B111D3781DBDED27AC7EEBF` |
| `bundle.json` | `B7BD7F19609584EE0ABA03DA8F5BE3A031FBEE476724FD22EB8E91AEBB4975AB` |

## Review remediation (2026-11-30)

Sau independent review, implementation đã sửa và có focused regression cho:

- Public cancel/priority chạy cùng `ApiKeyMiddleware` qua `AuthorizeControl`, gồm 401 khi thiếu credentials và controlled success khi credentials hợp lệ.
- Coordinator serialization, candidate `HoldingStandby`, handoff/epoch/revision/certificate fencing và readiness check ngay trước commit.
- Submission leases đóng ở Accepted/validation outcome; cutover/withdraw chờ pre-fence submissions; public-writer leases chặn activation/retire tới khi public response đóng.
- Response frame fencing theo active internal attempt, EOF-before-terminal và transport failure không còn thành empty success.
- Body copy dừng ngay sau 32 MiB; `Retry-After` được forward.
- Configuration invalidation chạm settings/auth cache/proxy/quota thật; candidate không còn quyền migrate shared DB mặc định.
- Signed manifest được so khớp với final bundle và toàn bộ on-disk payload phải nằm trong manifest; withdrawal lấy priority từ queue thật.
- UI detach không shutdown Keeper; aborted generation cleanup chờ public writer và update sau đó await cleanup.
- Install journal load lại durable records khi khởi tạo.

**Production vertical slice sau remediation:**

- `owner-control.proto` có authenticated named-pipe surface cho UI/updater. MAUI dùng remote `IOwnerControlClient`; process-exit/Dispose chỉ detach, còn operator Stop là authorized shutdown.
- Updater prepare qua role `Updater`; Owner tự launch/cutover/seal/activate/retire/rollback. Background handoff không dùng cancellation token của updater RPC.
- Public models/requests dùng cùng legacy endpoint helpers và API-key middleware.
- `owner-launch.json` được migration phát hành; data directory của smoke được cô lập khỏi production AppData.
- Explicit packaged smoke publish App/Keeper/Owner, sign bundle, start real processes, stage release B qua Updater và đạt `Committed` với dispatch owner mới. MAUI factory attach/detach không làm Owner chết.
- Restart journal lưu certificate và reconcile forward khi có authoritative new status; missing new chuyển `RecoveryRequired`.

T043 được hoàn tất với evidence dưới đây; T044 chờ independent review cuối.

## Follow-up production fixes

- First-run update tự gọi `--migrate-legacy` khi chưa có launch record; owner executable path trỏ đúng committed generation.
- Rollback khôi phục old authority trước RPC tới candidate có thể chết; candidate cleanup không được dispose channel trước terminal.
- Commit ghi cả `current-generation.json` và committed `owner-launch.json`; recovery coi committed runtime IDs đã retire là hoàn tất, không `RecoveryRequired` vĩnh viễn.
- Configuration revision được cấp tập trung tại Owner nên UI restart không làm mất invalidation.
- Trace relay không nhân đôi area và log relay chỉ notify, không insert trùng shared SQLite row.
- Updater role bị cấm `/Shutdown`; migration cũng đi qua elevation broker; release trust root chỉ override trong Debug test builds.
- Commit/Retire old cleanup tách khỏi committed state; cùng signed package được phép resume sau rollback.
- Full suite sau các fixes: **1741 pass / 0 fail / 2 explicit skips**. Packaged updater smoke hiện skip khi process elevated, không được tính là executed pass.

## Final independent review

Sau các follow-up fixes, independent reviewer xác nhận **Ready to merge: Yes**. T043–T044 đều đã hoàn tất. Các giới hạn dưới đây được giữ minh bạch và không bị diễn giải thành coverage bổ sung.

## Phạm vi và giới hạn evidence

- Handoff fixtures dùng thật Kestrel, HTTP connections và gRPC/named-pipe channels nhưng host trong test process. OS process continuity đã được chứng minh riêng ở throwaway spike (`spike-results.md`); chúng không được trình bày như cùng một coverage.
- `GenerationLifetimeTests` start/stop tiến trình `pwsh` thật để kiểm tra registered identity và unrelated process; không giả định đó là Keeper smoke test.
- Chưa chạy lại bằng actual released legacy binaries hoặc fault-inject disk-full vật lý. Bridge behavior được test bằng legacy executable sentinel và fault injection trước activation/repoint. Không ghi SC-001 cho lần migration đầu.
- Không có real LLM/provider quota hoặc production `%AppData%/router-balancing` nào bị dùng.
