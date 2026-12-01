using System.Text.RegularExpressions;

namespace RouterBalancing.Core.Logging;

/// <summary>Redact internal capabilities, public credentials và body trước khi log persist/relay.</summary>
internal static class SensitiveDataRedactor
{
    private static readonly Regex Credential = new(
        "(?i)(x-router-capability|x-api-key|api[-_]?key|authorization)(\\s*[:=]\\s*)(bearer\\s+)?(\\\"[^\\\"]*\\\"|[^\\s;,}]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex PublicBody = new(
        "(?i)(\\\"(?:body|messages|public_headers)\\\"\\s*:\\s*)(?:\\\"(?:\\\\.|[^\\\"])*\\\"|\\[[^\\]]*\\]|\\{[^{}]*\\})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ApiKeyToken = new("sk-[A-Za-z0-9_-]{4,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static string? Redact(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        var redacted = Credential.Replace(value, match =>
            match.Groups[1].Value + match.Groups[2].Value + "[REDACTED]");
        redacted = PublicBody.Replace(redacted, "$1\"[REDACTED]\"");
        return ApiKeyToken.Replace(redacted, "sk-[REDACTED]");
    }
}
