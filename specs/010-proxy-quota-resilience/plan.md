# Implementation Plan: Proxy và Quota Resilience

**Branch**: `010-proxy-quota-resilience` | **Date**: 2026-12-25 | **Spec**: [spec.md](spec.md)

## Summary

Mở rộng proxy và quota resilience bằng cách audit implementation hiện có, chuẩn hóa protocol/credential contract và thêm policy cooldown account có precedence rõ. Không tạo proxy stack mới nếu platform đã hỗ trợ.

## Technical Context

**Current areas**: `OutboundProxy`, `ProxyService`, `ProxyPool`, `ProxySelectionResolver`, `ProxyHealthHandler`, `RoundRobinWebProxy`, `ProviderQuotaGate`, `UsageDaily`.

**Platform options**: `SocketsHttpHandler.Proxy`, `WebProxy`, SOCKS endpoint trong `Uri`; cần kiểm tra .NET 10/Windows hành vi thực tế.

**Storage**: bảng `OutboundProxies` hiện có; AppSettings cho policy; có thể cần cột mới nếu cần TLS/certificate metadata an toàn.

**Testing**: local proxy stub, SOCKS fixture nếu có, integration test selection/failover, unit test precedence.

## Approach

1. **Audit hiện trạng**: xác định proxy hiện hỗ trợ scheme/auth/TLS đến đâu và vì sao cần mở rộng.
2. **Clarify TLS**: người dùng chọn ý nghĩa: HTTPS proxy, CONNECT tunnel, hay client certificate upstream.
3. **Protocol matrix**: định nghĩa hỗ trợ/kiểm chứng cho HTTP, HTTPS/CONNECT, SOCKS5, auth, TLS.
4. **Implement minimally**: ưu tiên `SocketsHttpHandler`/`WebProxy` hiện có; không tự viết SOCKS client trừ khi platform không đáp ứng.
5. **Rate-limit policy**: thêm setting account retry timeout mặc định 60s, 0 tắt; tích hợp với `ProviderQuotaGate` và `Retry-After` theo precedence đã chốt.
6. **Quota tool**: đọc UsageDaily + quota state hiện có; hiển thị source/confidence; không gọi upstream nếu không cần.
7. **Security**: credential chỉ lưu theo cơ chế hiện có; log redact.
8. **Test**: proxy stub success/auth/failure; cooldown boundary; 0 disables; no secret log.

## Files likely affected

```text
src/RouterBalancing.Core/Domain/Entities/OutboundProxy.cs
src/RouterBalancing.Core/Proxies/
src/RouterBalancing.Core/Engine/ProviderQuotaGate.cs
src/RouterBalancing.Core/Engine/DispatcherLoop.cs
src/RouterBalancing.Core/Settings/
src/RouterBalancing.Core/Usage/
router-balancing/Components/Pages/  # proxy/quota UI
router-balancing/Components/Shared/ # quota tool
router balancing test/Proxies/
router balancing test/Engine/
```

## Phases

1. Audit + clarify TLS/account semantics.
2. RED proxy protocol tests.
3. Implement proxy support có kiểm soát.
4. RED rate-limit policy tests và implement.
5. Quota tool.
6. Security/log review và full suite.

## Open questions before implementation

- “TLS” là HTTPS proxy, CONNECT over TLS, hay client certificate?
- SOCKS5 có cần auth UDP không hay chỉ TCP?
- Cooldown 60s là per account hay per provider? Hiện gate là provider-wide.
- `Retry-After` phải thắng setting hay setting là floor/ceiling?
- 0 tắt hoàn toàn cooldown mới hay quay về hành vi cũ?

## Risks

- .NET `WebProxy` có giới hạn với SOCKS/auth; có thể cần dependency hoặc OS proxy.
- Cooldown sai có thể làm request treo hoặc gọi liên tục khi đã limit.
- Quota tool có thể tạo cảm giác certainty từ dữ liệu suy diễn.
- Proxy credential là secret cao.

## Dependencies

- Nên làm sau `005` nếu quota tool cần stats/account dimensions ổn định.
- Không mix với provider compatibility trong cùng release trừ khi research chỉ ra nguyên nhân chung.