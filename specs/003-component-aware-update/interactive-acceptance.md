# Interactive Windows acceptance — thiết kế ngắn

**Trạng thái:** Đã được người dùng duyệt implementation.

## Intent và kết quả cần đạt

Fresh acceptance phải chứng minh UI thật vượt loading và fake request hoàn tất, sau đó tái sử dụng cùng cơ chế cho Windows logoff→logon. Credential-started process hiện start được App/Owner/Keeper nhưng không tạo `DevToolsActivePort` hoặc CDP listener, nên không đủ làm interactive UI evidence.

## Goals / non-goals / anti-goals

- Chạy standard user với isolated install/runtime/AppData và exact-PID/process cleanup.
- Tạo một interactive Windows session thật trên ephemeral GitHub runner; dùng scheduled task `/IT` và `/RL LIMITED` cho test process.
- Không đụng production AppData, production process, release hiện tại hoặc user settings ngoài runner.
- Không hạ oracle xuống process health. Nếu interactive session/CDP không sẵn sàng, scenario phải FAIL và giữ evidence.
- Không lưu credential vào repo, artifact, command line của test process hoặc log.

## Approaches đã cân nhắc

1. **RDP loopback trên ephemeral runner — đã chọn.** Tạm thêm standard user vào Remote Desktop Users, bật RDP nếu cần, dùng credential chỉ trong runner, rồi logoff và khôi phục settings.
2. Windows VM/desktop tương tác bên ngoài — đúng yêu cầu nhưng cần người dùng cung cấp; là fallback nếu RDP không khả thi.
3. Tiếp tục `ProcessStartInfo.UserName` — bị loại vì không tạo được CDP listener và không chứng minh interactive session.

## Thiết kế

1. Workflow admin tạo standard user như hiện tại. `Invoke-InteractiveSessionAcceptance.ps1` cài `RDS-RD-Server` nếu runner chưa có role (không auto-reboot; nếu Windows bắt buộc restart thì FAIL và chuyển Windows VM), thêm user vào Remote Desktop Users, ghi nhớ và khôi phục `fDenyTSConnections` cùng task/session state.
2. `cmdkey /generic:TERMSRV/localhost` giữ credential chỉ trong runner. Một `.rdp` file không chứa password dùng `authentication level:i:0`, CredSSP và kích thước desktop tối thiểu. `mstsc` được start theo exact PID; RDP session phải xuất hiện trong `qwinsta` trong deadline.
3. Scheduled task `/IT`, `/RL LIMITED` chạy `Invoke-UnelevatedAcceptance.ps1 -Interactive` trong session vừa tạo. Chế độ này chạy test trực tiếp trong current interactive user, không lồng thêm credential process start.
4. Test hiện tại giữ nguyên Owner `/health`, real WebView CDP/DOM readiness và fake request. Không tăng timeout để che lỗi.
5. Cleanup luôn chạy trong `finally`: xóa scheduled task, `cmdkey` entry và `.rdp` file; logoff đúng RDP session; stop đúng `mstsc` PID; khôi phục `fDenyTSConnections`; user được workflow hiện có xóa.
6. Nếu RDP handshake/session/CDP thất bại, ghi redacted diagnostics và trả failure. Không tự chuyển sang noninteractive fallback.

## Phần còn để implementation kiểm chứng

- Credential supplier của `mstsc` trên Windows Server hiện tại có cần điều chỉnh RDP security-layer flags hay không.
- Cách lấy session ID đúng username để logoff, không đóng session của runner admin.
- Evidence cần đủ để phân biệt RDP handshake failure, task start failure và UI failure mà không lộ password.

Sau khi thiết kế này được duyệt, implementation sẽ cập nhật `spec.md`/`plan.md`/`tasks.md` hiện có, không tạo plan song song.

## Evidence 2026-12-08 — one-time self-hosted desktop

- Người dùng cho phép đăng ký `DESKTOP-MSI` làm self-hosted runner **chỉ một lần**, không service/auto-start và không mở firewall/RDP. Runner chạy trong Console session 1 với interactive Explorer; production `v1.12.4` không bị đóng hay thay đổi.
- Run `48052823208` vượt prerequisite, publish/build, khởi động thành công root App/Owner/Keeper và mở được WebView CDP. UI vẫn `Loading...` sau 60 giây tại `WaitingForUiReadiness`, nên T017 **không đạt**; chưa tới fake request.
- Artifact `interactive-windows-acceptance-48052823208` chứng minh `appRunning=true`, migration `Committed`, CDP page target tồn tại và `last body=Loading...`. Artifact chưa thu console exception/network failure nên chưa đủ căn cứ để sửa production.
- Sau run, runner process đã dừng, registration trên GitHub đã xóa (`total_count=0`), thư mục runner local đã xóa và workflow self-hosted đã gỡ khỏi branch. Không có runner persistent hoặc inbound access mới.
- Finding `autostart` của full-project review đã bị rút là false positive: `git show 6120789...` xác nhận attribute này có từ initial MAUI template và không có custom `Blazor.start()` là startup pattern hiện có. Root cause `Loading...` vẫn chưa được chứng minh. Finding 02 về sync-over-async là defect thật và là candidate cần kiểm chứng, không phải kết luận root cause. Chi tiết bản corrected: `.superpowers/review/full-project-2026-12-09/01-ui.md`. Lần acceptance tiếp theo vẫn cần được người dùng cho phép riêng, phải chứng minh Dashboard/request thật và thu console/network/component errors; không tăng timeout hoặc hạ oracle.
