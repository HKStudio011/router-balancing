# Interactive Windows acceptance — thiết kế ngắn

**Trạng thái:** DEFERRED 2026-12-14 theo quyết định của người dùng. Không tiếp tục scheduled-task helper trong Windows Sandbox; chưa có fresh UI/Windows-logon acceptance PASS và deferral vẫn chặn release.

## Intent và kết quả cần đạt

Fresh acceptance phải chứng minh UI thật vượt loading và fake request hoàn tất, sau đó tái sử dụng cùng cơ chế cho Windows logoff→logon. Credential-started process hiện start được App/Owner/Keeper nhưng không tạo `DevToolsActivePort` hoặc CDP listener, nên không đủ làm interactive UI evidence.

## Goals / non-goals / anti-goals

- Chạy standard user với isolated install/runtime/AppData và exact-PID/process cleanup.
- Tạo một interactive Windows session thật trên Windows Sandbox hoặc ephemeral GitHub runner; dùng scheduled task interactive với `/RL LIMITED` cho test process.
- Không đụng production AppData, production process, release hiện tại hoặc user settings ngoài runner.
- Không hạ oracle xuống process health. Nếu interactive session/CDP không sẵn sàng, scenario phải FAIL và giữ evidence.
- Không lưu credential vào repo, artifact, command line của test process hoặc log.

## Approaches đã cân nhắc

1. **Windows Sandbox cho local acceptance — đã chọn.** Desktop tương tác có sẵn, môi trường ephemeral và không cần RDP/firewall/credential. Repo được map read-only; chỉ evidence được map read-write.
2. **RDP loopback trên ephemeral runner — giữ cho CI nhưng hiện bị chặn.** `InstallRdpSessionHost` cần restart trên GitHub-hosted runner; không auto-reboot hoặc hạ oracle.
3. Tiếp tục `ProcessStartInfo.UserName` — bị loại vì không tạo được CDP listener và không chứng minh interactive session.

## Thiết kế Windows Sandbox

1. Host tái sử dụng `publish-generation.ps1`, `publish-component-package.ps1` và test build hiện có để tạo package/test DLL. File `.wsb` được sinh trong evidence root, map repo read-only và evidence read-write, rồi mở bằng `WindowsSandbox.exe`.
2. `LogonCommand` chạy inner script trong Sandbox. Script cài .NET Runtime 10 + ASP.NET Core Runtime 10 cho test host và WebView2 Runtime trong môi trường ephemeral (App/Owner/Keeper đã self-contained), không thay đổi host hoặc production install/AppData.
3. Inner script tạo temporary local standard user trong guest. Một helper có credential chỉ trong bộ nhớ tạo interactive logon token trên desktop hiện có và đăng ký/start task của chính standard user; helper không chạy acceptance. Scheduled task `/IT`, `/RL LIMITED` của đúng standard user chạy `Invoke-UnelevatedAcceptance.ps1 -Interactive`. Task phải ghi evidence về user, session và non-admin token; thiếu interactive session, sai user hoặc process vẫn elevated là FAIL. Không dùng group task `BUILTIN\Users` làm bằng chứng standard vì thực nghiệm vẫn trả elevated token.
4. Test giữ nguyên Owner `/health`, real WebView CDP/DOM readiness và fake request. Không tăng timeout để che lỗi; nếu còn `Loading...`, phải giữ runtime console/network/component evidence trước khi sửa production.
5. Cleanup luôn xóa scheduled task, temporary standard user và chỉ dừng helper/test process do harness tạo. Test/evidence trung gian nằm trong guest-local work directory; inner admin copy evidence ra mapped folder. Đóng Sandbox xóa toàn bộ runtime/state/AppData trong guest; host chỉ giữ evidence ở mapped folder.
6. Không tạo persistent runner/service/auto-start/firewall/RDP access. Không tự chuyển sang noninteractive fallback.

## Phần còn để implementation kiểm chứng

- Helper của temporary standard user có tạo interactive token trên desktop hiện có để scheduled task `/IT` chạy đúng user hay không; phải kiểm bằng evidence, không suy đoán từ process/task registration thành công.
- Runtime installer và WebView2 có sẵn/khả dụng trong guest; lỗi download/install phải được tách khỏi UI failure.
- Evidence cần phân biệt bootstrap failure, task start failure và UI failure mà không lộ credential/secret/prompt body.

Thiết kế Sandbox thay RDP cho local acceptance đã được ghi vào `plan.md`/`tasks.md`; không tạo plan song song.

## Evidence 2026-12-08 — one-time self-hosted desktop

- Người dùng cho phép đăng ký `DESKTOP-MSI` làm self-hosted runner **chỉ một lần**, không service/auto-start và không mở firewall/RDP. Runner chạy trong Console session 1 với interactive Explorer; production `v1.12.4` không bị đóng hay thay đổi.
- Run `48052823208` vượt prerequisite, publish/build, khởi động thành công root App/Owner/Keeper và mở được WebView CDP. UI vẫn `Loading...` sau 60 giây tại `WaitingForUiReadiness`, nên T017 **không đạt**; chưa tới fake request.
- Artifact `interactive-windows-acceptance-48052823208` chứng minh `appRunning=true`, migration `Committed`, CDP page target tồn tại và `last body=Loading...`. Artifact chưa thu console exception/network failure nên chưa đủ căn cứ để sửa production.
- Sau run, runner process đã dừng, registration trên GitHub đã xóa (`total_count=0`), thư mục runner local đã xóa và workflow self-hosted đã gỡ khỏi branch. Không có runner persistent hoặc inbound access mới.
- Finding `autostart` của full-project review đã bị rút là false positive: `git show 6120789...` xác nhận attribute này có từ initial MAUI template và không có custom `Blazor.start()` là startup pattern hiện có. Root cause `Loading...` vẫn chưa được chứng minh. Finding 02 về sync-over-async là defect thật và là candidate cần kiểm chứng, không phải kết luận root cause. Chi tiết bản corrected: `.superpowers/review/full-project-2026-12-09/01-ui.md`. Lần acceptance tiếp theo vẫn cần được người dùng cho phép riêng, phải chứng minh Dashboard/request thật và thu console/network/component errors; không tăng timeout hoặc hạ oracle.

## Evidence 2026-12-13 — Windows Sandbox bootstrap và identity blocker

- Host phải theo dõi `WindowsSandboxRemoteSession.exe`; `WindowsSandbox.exe` là launcher thoát sớm. Repo mapping read-only/evidence read-write và package/test copy đã chạy được.
- Cài .NET Runtime + ASP.NET Core Runtime 10.0.16 thành công, `--list-runtimes` có đủ hai frameworks; ASP.NET Core package đơn lẻ không chứa `dotnet.exe`/`Microsoft.NETCore.App`. WebView2 đã có sẵn trong guest.
- Group task `BUILTIN\Users` với `RunLevel Limited` tạo context `isAdministrator=true`, nên bị loại làm standard-user evidence.
- Admin đăng ký `/IT` cho temporary standard user và chính standard user tự đăng ký/start task đều dừng ở `SCHED_S_TASK_HAS_NOT_RUN (0x41303)` sau 90 giây; không có task-context mới hoặc TaskScheduler events. Helper credential không tạo điều kiện interactive logon mà Task Scheduler chấp nhận.
- Không có fresh UI result và không được suy ra root cause `Loading...` từ các lỗi bootstrap này. Theo stop rule, hướng helper đã dừng; quyết định tiếp theo là ephemeral autologon thật hoặc external interactive Windows VM, không phải thêm scheduled-task workaround.

## Evidence 2026-12-21 — DESKTOP-81BG RDP and Avast blocker

- RDP loopback qua SSH tunnel tạo được real interactive standard-user session `rbGates` sau khi logoff console; identity capture xác nhận `IsAdmin=False`, Medium IL và session RDP đang active. Cơ chế này đủ để chạy T032, nhưng không được xem là PASS khi acceptance fail.
- T032 fail ở lần restart `v1.12.4` sau seed. Probe trực tiếp cho thấy first start healthy, kill tree xong và mutex không còn holder; sau đó `router-balancing.exe` trong install root biến mất trong 1 giây. Avast chest ghi `IDP.Generic` cho đúng file exe tại các root T032/probe và một script probe; đây là quarantine của host, không phải bằng chứng lỗi product.
- Mọi interactive gate trên `DESKTOP-81BG` cần được xem là bị chặn cho tới khi người dùng duyệt exclusion/restore phù hợp hoặc chuyển sang host sạch. Không tự tắt/quarantine-bypass AV và không đổi production code theo failure này.

## Evidence 2026-12-21 — T032 PASS sau exclusion + fix product

- Người dùng tự thêm Avast exclusion cho gate root; canary probe xác nhận binary không còn bị quarantine; seeded restart `v1.12.4` chạy ổn định về sau.
- Sau fix product (StableLaunch startup failure → `LegacyRestoreWatcher` tải previous + restore `v1.12.4`, theo US3 scenario 2) và redesign injection (giữ `configuredPort=8417` đến trace `AppStartFailed` rồi giải phóng), T032 **PASS** trên rbGates **session 3** thật (`IsAdmin=False`, Medium IL, task interactive `/RL LIMITED`): xUnit 1/1 trong 2m33s; outcome `RolledBack` (`legacyProcessId=15048`); Owner mới bind fail `address already in use`; watcher download/verify/restore thật từ GitHub release; hash/owned health/request/settings/dataset verify đủ.
- Cơ chế RDP loopback qua SSH (XPPipe) + scheduled task interactive đã được chứng minh đủ cho acceptance standard-user trên `DESKTOP-81BG`. Chi tiết + evidence: `verification.md` mục "T032 PASS — 2026-12-21"; local `D:\Temp\rb-gates-20261220\evidence\t032-rerun\`.
- T008/T017/T020/T038 vẫn OPEN; fresh UI/CDP acceptance vẫn chưa có PASS nên deferral theo thiết kế ở trên vẫn chặn release decision.
