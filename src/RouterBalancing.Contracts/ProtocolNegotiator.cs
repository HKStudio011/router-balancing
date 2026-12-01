namespace RouterBalancing.Contracts.Keeper.V1;

/// <summary>Kết quả negotiate exact-major và additive capabilities.</summary>
public sealed record ProtocolNegotiation(bool Compatible, uint Minor, string Reason,
    IReadOnlyList<string> Capabilities);

/// <summary>Quy tắc tương thích protocol dùng chung giữa Socket Owner và Keeper.</summary>
public static class ProtocolNegotiator
{
    /// <summary>
    /// Chấp nhận chỉ khi major khớp và mọi required capability đều được hỗ trợ.
    /// Minor negotiated là giá trị nhỏ hơn giữa hai phía.
    /// </summary>
    public static ProtocolNegotiation Negotiate(uint clientMajor, uint clientMinor,
        uint serverMajor, uint serverMinor, IEnumerable<string> requiredCapabilities,
        IEnumerable<string> supportedCapabilities)
    {
        ArgumentNullException.ThrowIfNull(requiredCapabilities);
        ArgumentNullException.ThrowIfNull(supportedCapabilities);

        if (clientMajor != serverMajor)
            return new ProtocolNegotiation(false, 0, "Protocol major mismatch.", []);

        var supported = new HashSet<string>(supportedCapabilities, StringComparer.Ordinal);
        var required = requiredCapabilities.Distinct(StringComparer.Ordinal).ToList();
        var missing = required.Where(capability => !supported.Contains(capability)).ToList();
        if (missing.Count > 0)
        {
            return new ProtocolNegotiation(false, 0,
                $"Missing required capability: {string.Join(',', missing)}.", []);
        }

        return new ProtocolNegotiation(true, Math.Min(clientMinor, serverMinor), string.Empty, required);
    }
}
