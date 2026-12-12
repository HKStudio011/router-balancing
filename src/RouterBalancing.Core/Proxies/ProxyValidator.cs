using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace RouterBalancing.Core.Proxies;

/// <summary>
/// Validate bản nháp form proxy (không cần DB — duplicate ở service).
/// Trả key lỗi i18n (không text literal) — pattern <c>ProviderValidator</c>.
/// </summary>
public static class ProxyValidator
{
    /// <summary>Kiểm tra toàn bộ rule; dictionary rỗng = hợp lệ.</summary>
    public static IReadOnlyDictionary<string, string> Validate(ProxyDraft draft)
    {
        var errors = new Dictionary<string, string>();

        if (draft.Scheme?.Trim().ToLowerInvariant() is not ("http" or "socks5"))
        {
            errors[nameof(ProxyDraft.Scheme)] = "proxies.error.scheme";
        }

        if (string.IsNullOrWhiteSpace(draft.Host)
            || !TryNormalizeHost(draft.Host, out _))
        {
            errors[nameof(ProxyDraft.Host)] = "proxies.error.host";
        }

        if (draft.Port is < 1 or > 65535)
        {
            errors[nameof(ProxyDraft.Port)] = "proxies.error.port";
        }

        return errors;
    }

    /// <summary>
    /// Chuẩn hóa host thuần DNS/IP/IPv6 để endpoint lưu và reload luôn dựng được URI;
    /// không chấp nhận userinfo, path/query/fragment hoặc whitespace nội bộ.
    /// </summary>
    internal static bool TryNormalizeHost(string? host, out string normalizedHost)
    {
        normalizedHost = string.Empty;
        if (string.IsNullOrWhiteSpace(host)) return false;
        var candidate = host.Trim();
        if (candidate.Any(char.IsWhiteSpace)) return false;
        if (candidate.StartsWith('[') || candidate.EndsWith(']'))
        {
            if (candidate.Length < 3 || !candidate.StartsWith('[') || !candidate.EndsWith(']'))
                return false;
            candidate = candidate[1..^1];
        }

        var hostType = Uri.CheckHostName(candidate);
        try
        {
            switch (hostType)
            {
                case UriHostNameType.Dns:
                    candidate = new IdnMapping().GetAscii(candidate).ToLowerInvariant();
                    if (!IsValidDnsName(candidate)) return false;
                    break;
                case UriHostNameType.IPv4:
                    if (!IPAddress.TryParse(candidate, out var ipv4)
                        || ipv4.AddressFamily != AddressFamily.InterNetwork) return false;
                    candidate = ipv4.ToString();
                    break;
                case UriHostNameType.IPv6:
                    if (!IPAddress.TryParse(candidate, out var ipv6)
                        || ipv6.AddressFamily != AddressFamily.InterNetworkV6) return false;
                    candidate = $"[{ipv6}]";
                    break;
                default:
                    return false;
            }

            // UriBuilder là backstop cuối: chỉ persist dạng mà chính endpoint reader dựng lại
            // nguyên vẹn, tránh lưu chuỗi có thể đổi ý nghĩa khi ghép scheme://host:port.
            var uri = new UriBuilder("http", candidate, 8080).Uri;
            if (!string.Equals(uri.Host, candidate, StringComparison.OrdinalIgnoreCase)) return false;
            normalizedHost = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException)
        {
            return false;
        }
    }

    private static bool IsValidDnsName(string host)
    {
        if (host.Length is 0 or > 253) return false;
        foreach (var label in host.Split('.'))
        {
            if (label.Length is 0 or > 63 || label.StartsWith('-') || label.EndsWith('-'))
                return false;
            if (label.Any(c => (c is < 'A' or > 'Z') && (c is < 'a' or > 'z')
                && (c is < '0' or > '9') && c != '-'))
                return false;
        }
        return true;
    }
}
