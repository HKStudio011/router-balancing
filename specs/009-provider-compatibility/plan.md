# Implementation Plan: Provider Compatibility

**Branch**: `009-provider-compatibility` | **Date**: 2026-12-25 | **Spec**: [spec.md](spec.md)

## Summary

Tách thành research gate và implementation gate. Chỉ sửa production sau khi có evidence về opencode2api/OpenCode v2 và Antigravity/Codex.

## Technical Context

**External sources**: opencode2api repo/forks, OpenCode v2 docs/issues, 9router repo.

**Current code**: OpenCode fingerprint/sidecar hiện có trong `OpenCodeFreeFingerprint`, `sidecar/opencode-proxy`, free provider catalog và provider config.

**Testing**: fixture request shape, integration test dispatcher/classifier, probe có kiểm soát.

**Constraints**: Không vi phạm license/ToS; không log secret; không dùng production quota nếu fixture đủ.

## Approach

1. **Inventory current state**: đọc code OpenCode v2 hiện có và backlog E1/E2; xác định khoảng cách.
2. **Research opencode2api**: tìm repo chính/fork còn hoạt động, release/commit, OpenCode v2 support, auth, rate limit, license.
3. **Probe plan**: dùng fixture/local fake trước; probe thật chỉ với thông tin không nhạy cảm và có giới hạn.
4. **Decision A/B/C**:
   - A: cập nhật adapter/sidecar hiện tại theo v2.
   - B: tích hợp fork/opencode2api như dependency/service riêng nếu giấy phép và vận hành cho phép.
   - C: ẩn OpenCode provider và ghi điều kiện làm lại.
5. **Research 9router**: tách cơ chế Antigravity/Codex khỏi code copy; đánh giá auth, model mapping, streaming, quota.
6. **Adapter design**: nếu khả thi, map vào ProviderType/endpoint hiện có; không tạo core routing mới.
7. **Implement có test**: chỉ sau decision; UI hide/show phải xử lý cấu hình cũ.
8. **Verify**: full suite, review, security/privacy check nếu auth thay đổi.

## Files likely affected

```text
src/RouterBalancing.Core/Providers/
src/RouterBalancing.Core/Engine/             # classification nếu cần
sidecar/opencode-proxy/
router-balancing/Components/Pages/Providers.razor
docs/ hoặc specs/009-provider-compatibility/research.md
router balancing test/Providers/
```

## Phases

1. Research report OpenCode v2.
2. Probe/decision.
3. Research 9router/Antigravity/Codex.
4. Implementation adapter nếu pass.
5. UI hide/compatibility nếu fail.
6. Review/convergence.

## Open questions before implementation

- “opencode2api” là repo nào chính xác và fork nào được xem là nguồn uy tín?
- Antigravity/Codex là provider/model hay cơ chế account?
- Nếu opencode2api là service riêng, app sẽ gọi sidecar, subprocess hay dependency?
- Khi ẩn OpenCode, preset đã tồn tại phải được xử lý thế nào?

## Risks

- Research dựa repo chết/sai version.
- Probe có thể vi phạm ToS hoặc tốn quota.
- Fork có license không cho phép tích hợp.
- Provider auth mới có thể đưa secret vào log nếu không cẩn thận.

## Dependencies

- Không phụ thuộc UI/Core separation, nhưng nên tránh thay provider trong cùng release với observability lớn.