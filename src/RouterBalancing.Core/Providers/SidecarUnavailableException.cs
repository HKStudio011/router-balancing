namespace RouterBalancing.Core.Providers;

/// <summary>
/// Lỗi cục bộ khi không thể start/duy trì sidecar; không phải lỗi connect tới outbound proxy
/// nên không được đánh down proxy trong <c>ProxyHealthHandler</c>.
/// </summary>
public sealed class SidecarUnavailableException(string message) : Exception(message);
