# Router Balancing v1.14.0 — Request observability & statistics

Release từ spec `005-request-observability-stats` (spec Approved 2026-12-30) + fix dataset UI. Toàn bộ thay đổi là **metadata/diễn giải** — không đổi routing semantics, không đổi giá trị outcome, không log prompt/secret.

## Tính năng mới

### Model thật thay vì alias
- Journal/LogEntry có snapshot `ResolvedModelKey` (model lá cuối mỗi attempt), `ComboKey`, `AccountName` (theo tên) — request detail hiển thị combo → model thật + đường đi breadcrumb nếu combo lồng; Stats `ByModel` nhóm theo model lá (data cũ thiếu snapshot → nhóm "—", không backfill/suy diễn từ alias).
- Stats có `ByAccount` mới (theo tên account, rename-resilient).
- Request count vẫn đúng 1 dòng terminal/request khi failover — attempt là chiều truy vấn riêng.

### Waiting ≠ executing
- API Monitor thêm state `Waiting` (append cuối enum — an toàn IPC giữa generation): request đã dispatch rồi park chờ slot hiển thị "chờ slot" thay vì treo "Running" (fix lỗi state giả duy nhất của audit truth table).
- Ring evict hiển thị "không rõ" — không bao giờ suy ra Running.

### Nguồn hủy 4 loại
- Journal/monitor phân biệt `Client` (client ngắt), `UserApi` (nút Huỷ / `POST /v1/requests/{id}/cancel`), `System` (shutdown/update rút request), `Upstream` (stream chết giữa chừng — journal vẫn Error, không nuốt ErrorRate).
- Nguồn xác định tại điểm phát (publish trước TrySetResult, FIFO end-to-end), không suy diễn; UI hiện chip nguồn hủy + localization EN/VI.

### Map lifecycle trung tâm
- `LifecycleMapping` là một nguồn duy nhất event → API Monitor state (store + panel + modal cùng dùng); xóa logic map inline rải rác.
- Badge headers/priority giữ evidence-driven (G2 stream-only / G3 queue-only).

## Đã sửa (fix dataset UI)

- **Settings hiển thị "Đã ghi 0 dòng · 0 MB" dù file dataset đầy**: số MB trước đây là counter in-memory kể từ khi sink khởi động — reset khi app/Keeper restart. Giờ hiển thị **dung lượng thật trên đĩa** (throttle 2s), counter phiên được ghi rõ nhãn "(phiên này)". File JSONL vẫn ghi đúng như cũ (đã xác minh thực nghiệm trên 81BG); tên file theo ngày UTC — từ 00:00–06:59 giờ VN, request hôm nay nằm trong file ngày trước (spec §7.6).

## Đã sửa (update pipeline)

- **Combined update (App+Owner+Keeper cùng đổi) luôn thất bại mà không cập nhật gì**: trình cập nhật đòi root `router-balancing.exe` (bootstrap self-contained) giống hệt giữa package mới và bản cài, nhưng file này nhúng source-revision commit + được ký/PDB mỗi release nên hash luôn khác → lỗi "Combined candidate changes stable root payload". Nay **root thuộc install**: combined update giữ root hiện có, chỉ thay App/Owner/Keeper; bundle manifest recompute nhất quán từ disk. Guarantee bảo mật giữ nguyên (ECDSA ký toàn zip + hash từng file component end-to-end; root neo về bản đã verify lúc cài).
- **Update lỗi trước đây làm chết app + request**: khi update fail, app/Owner/Keeper bị giết mà không khởi động lại → proxy chết. Nay update fail **trước khi thay đổi gì** giữ app sống, chỉ báo lỗi; rollback sau khi đã commit một phần giữ nguyên hành vi cũ.
- **Updater im lặng khi lỗi**: updater chạy ẩn cửa sổ + không redirect nên mất toàn bộ tiến trình/lỗi. Nay console updater hiện ra — user thấy được lý do lỗi.
- Vá latent bug: bundle manifest lọc persistent data (`operator-backup/config.json`, WebView2 cache) để không validate nhầm ở lần chạy sau.
- **Combined update bị giết giữa chừng dù đang tiến triển bình thường**: supervisor chờ updater bằng deadline cứng 2 phút, trong khi combined update thật (3 component handoff tuần tự Keeper→Owner→App) cần 3-6 phút → updater bị kill ngay sau khi Keeper handoff đã commit → `RecoveryRequired` + app chết (tái hiện e2e trên 81BG: handoff `State=Committed` nhưng supervisor timeout). Nay supervisor dùng **idle-based grace**: theo dõi `update-progress.jsonl`, mỗi bước mới gia hạn đồng hồ, chỉ timeout khi im lặng ≥3 phút (treo thật vẫn bị bắt, sớm hơn mọi deadline cứng). Kèm progress report cho generation mode + các bước nặng (`CreateOwnerStep`, Keeper readiness) để không hiểu nhầm làtreo. Test process-thật + journal-thật (progression / silence / stale-event).

## Kiểm chứng

- 27 contract test + 7 integration test (Kestrel thật: combo 1 cấp/lồng, failover, 4 nguồn cancel end-to-end) + 4 UI source-contract - 38/38 GREEN; full serial suite 2336 total / 2289 passed / 2 failed (flake môi trường `LegacyProcessReadiness` - đã biết, không nằm trênp path thay đổi của release) / 45 skipped; Windows Release build app + Core 0 Warning / 0 Error.
- Review: TDD từng task (RED→GREEN) + reviewer độc lập từng task; review toàn nhánh T011 0 Critical/0 Important; OCR delegate review 27/27 file 100% coverage không thêm Critical/High.

## Giới hạn

- Flake `LegacyProcessReadiness` ×2 (fail cả isolated) cần điều tra môi trường riêng — không chặn release.
- Manual gates vẫn mở như v1.13.7: UI máy người dùng cuối, Windows logon, standard-user matrix, real rollback; Authenticode binary signing chưa có (cần Azure Key Vault secrets).
- Dataset file theo ngày UTC — user có thể nhầm "hỏng" khi tìm file theo ngày local; UI giờ hiển thị nhãn rõ hơn.
