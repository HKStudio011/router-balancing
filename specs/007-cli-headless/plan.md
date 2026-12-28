# Implementation Plan: CLI và Headless Mode

**Branch**: `007-cli-headless` | **Date**: 2026-12-25 | **Spec**: [spec.md](spec.md)

**Dependency bắt buộc**: `006-ui-core-separation` phải hoàn thành để CLI reuse Core mà không kéo UI/MAUI.

## Summary

Tạo headless host/CLI mỏng trên Core và cơ chế Owner/Keeper hiện có. CLI chỉ là composition root + command parser + exit code/log, không copy engine.

## Technical Context

**Language/Version**: C# / .NET 10.

**Primary dependencies**: `RouterBalancing.Core`, `RouterBalancing.SocketOwner`, `RouterBalancing.Keeper`, settings/DB hiện có.

**Storage**: SQLite và runtime state hiện có; không thêm store riêng.

**Testing**: xUnit cho command/exit code; process integration test start/status/stop; package/publish test.

**Target platform**: Windows x64 trước; thiết kế không phụ thuộc UI nhưng chưa cam kết nền tảng khác.

**Constraints**: Reuse Owner/Keeper; không tạo pipeline song song; không log secret; phải xử lý single-instance với UI.

## Approach

1. **Spike ownership model**: quyết định CLI attach Owner hiện có hay start Owner mới; đối chiếu `OwnerControlClientFactory`, `SingleInstanceGuard`, update drain.
2. **Chọn project shape**: ưu tiên project CLI riêng, ví dụ `src/RouterBalancing.Cli`, reference Core/Contracts; không reference UI. Nếu MAUI app cần expose `--headless`, chỉ delegate sang cùng host.
3. **Command tối thiểu**: `start`, `stop`, `status`, có thể `run --foreground`; command cuối chốt sau clarify.
4. **Exit code contract**: 0 thành công, mã riêng cho already running/not running/config error/runtime error.
5. **Logging**: dùng log/progress hiện có; console output chỉ chứa thông tin đã redact.
6. **Safety**: không kill broad theo tên process; dùng exact PID/role state như update/lifecycle hiện có.
7. **Packaging**: chỉ thêm CLI entry vào package khi release cần phân phối; không làm phình payload hiện có.

## Files likely affected

```text
src/RouterBalancing.Cli/              # project mới, tên chốt khi spike
router-balancing.slnx
router-balancing/MauiProgram.cs       # nếu hỗ trợ --headless delegate
src/RouterBalancing.Core/             # seams cần thiết, hạn chế thay đổi
scripts/publish-component-package.ps1 # chỉ nếu CLI được đóng gói
router balancing test/                # CLI/headless integration tests
```

## Phases

1. Spike process ownership và single-instance; ghi decision.
2. RED test cho start/status/stop/exit code.
3. Implement CLI host tối thiểu.
4. Integration với Owner/Keeper và DB settings.
5. Safety test orphan/port/migration/update.
6. Packaging/review/convergence.

## Open questions before implementation

- CLI standalone hay MAUI app có option `--headless`?
- Cần cài dưới Windows Service/Task Scheduler hay chỉ chạy process foreground?
- `start` phải background hay foreground mặc định?
- UI đang chạy thì CLI attach, báo already running, hay cho phép cùng lúc?
- CLI có cần điều khiển request/queue hay chỉ lifecycle?

## Risks

- Hai host UI/CLI có thể race Owner state nếu không dùng chung lifecycle.
- Exit code không chuẩn làm automation sai.
- Đóng gói CLI có thể làm tăng package; phải đo như hygiene guard.
- Headless có thể vô tình bỏ base tray/error notification; cần log/kênh chẩn đoán thay thế.

## Dependencies

- Sau `006`.
- Trước hoặc song song có thể với `008`, nhưng không kéo visual changes vào CLI.