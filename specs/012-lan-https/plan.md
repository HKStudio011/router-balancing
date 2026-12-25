# Implementation Plan: HTTPS cho LAN

**Branch**: `012-lan-https` | **Date**: 2026-12-25 | **Spec**: [spec.md](spec.md)

## Summary

Mở rộng `ProxyHost`/Socket Owner listener sang HTTPS có certificate lifecycle rõ, giữ LAN policy hiện có làm nguồn bật/tắt. Ưu tiên certificate do người dùng kiểm soát thay vì auto trust.

## Technical Context

**Current**: `ProxyHost.ResolveBindAddress` chọn loopback/any; generational Owner public listener hiện được cấu hình qua settings `LanAccess`/`Port`.

**Platform**: Windows certificate store, Kestrel HTTPS, firewall; có thể dùng PFX hoặc certificate store.

**Security**: private key là sensitive; không log/ export kèm backup mặc định.

**Testing**: Kestrel integration test binding, certificate validation, LAN smoke từ máy/container khác nếu môi trường cho phép.

## Approach

1. **Decide certificate source**: PFX do người dùng chọn, certificate store, hoặc development self-signed có hướng dẫn trust.
2. **Decide HTTP/HTTPS transition**: song song, redirect, hay thay thế khi LAN bật.
3. **Extend settings/binding**: thêm HTTPS port/certificate reference mà không phá port hiện có.
4. **Implement binding**: cập nhật cả legacy `ProxyHost` và generational Owner listener nếu cả hai đường còn được hỗ trợ.
5. **Certificate status**: hiển thị source/subject/SAN/expiry; không hiển thị private key.
6. **Error handling**: certificate hết hạn/hỗn loạn → log redact + UI action.
7. **Firewall**: hướng dẫn rule, không tự mở broad không cần thiết.
8. **Verify**: local HTTPS test và LAN test có kiểm soát.

## Files likely affected

```text
src/RouterBalancing.Core/Server/ProxyHost.cs
src/RouterBalancing.Core/Server/ProxyApp.cs
src/RouterBalancing.SocketOwner/
router-balancing/Components/Pages/SettingsPanel.razor
router-balancing/Services/
scripts/                                      # nếu cần certificate helper
router balancing test/Server/
```

## Phases

1. Clarify certificate source và HTTP transition.
2. RED binding/certificate tests.
3. Implement settings/binding.
4. Status/error UI.
5. LAN smoke test.
6. Security review và full suite.

## Open questions before implementation

- Tự tạo self-signed hay chỉ nhận PFX/certificate có sẵn?
- HTTP hiện có giữ song song, redirect, hay tắt khi HTTPS bật?
- Certificate lưu ở store nào và update có giữ không?
- Có cần reload certificate không restart không?
- Client trong LAN là máy tin cậy hay môi trường công cộng hơn?

## Risks

- Tự cài trust root là hành vi nhạy cảm.
- Private key lộ qua log/backup.
- Dual listener làm tăng port/firewall surface.
- LAN test không tái hiện được sẽ chỉ chứng minh loopback.

## Dependencies

- Nên làm sau khi startup/package hygiene ổn định để certificate không bị đóng gói nhầm vào payload.
- Security review bắt buộc.