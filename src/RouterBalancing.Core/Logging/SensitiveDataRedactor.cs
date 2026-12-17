using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RouterBalancing.Core.Logging;

/// <summary>Redact internal capabilities, public credentials và body trước khi log persist/relay.</summary>
public static class SensitiveDataRedactor
{
    private static readonly HashSet<string> SensitiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "apiKey", "xApiKey", "xRouterCapability", "authorization", "capability", "privateKey", "clientKey", "secret", "password",
        "accessToken", "refreshToken", "idToken", "clientSecret", "apiSecret", "token",
        "credential", "credentials", "messages", "input", "body", "publicHeaders",
        "prompt", "response", "requestBody", "responseBody",
    };

    private static readonly Regex JsonCredential = new(
        "(?i)\\\"(x-router-capability|x-api-key|api[-_]?key|authorization|capability|privateKey|clientKey|secret|password)\\\"\\s*:\\s*\\\"(?:\\\\.|[^\\\"])*\\\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Credential = new(
        "(?i)(x-router-capability|x-api-key|api[-_]?key|authorization|capability|privateKey|clientKey|secret|password)(\\s*[:=]\\s*)(bearer\\s+)?(\\\"[^\\\"]*\\\"|[^\\s;,}]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex PublicBody = new(
        "(?i)(\\\"(?:body|messages|public_headers|prompt|response|requestBody|responseBody)\\\"\\s*:\\s*)(?:\\\"(?:\\\\.|[^\\\"])*\\\"|\\[[^\\]]*\\]|\\{[^{}]*\\})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ApiKeyToken = new("sk-[A-Za-z0-9_-]{4,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex PrivateKeyBlock = new(
        "-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\\s\\S]+?-----END [A-Z0-9 ]*PRIVATE KEY-----",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Redact JSON recursively, including nested serialized JSON, then apply plain-text rules.</summary>
    public static string? Redact(string? value)
    {
        return string.IsNullOrEmpty(value) ? value : RedactText(value);
    }

    private static string RedactText(string value)
    {
        var redacted = RedactEmbeddedJson(value);
        redacted = JsonCredential.Replace(redacted, match =>
            $"\"{match.Groups[1].Value}\":\"[REDACTED]\"");
        redacted = Credential.Replace(redacted, match =>
            match.Groups[1].Value + match.Groups[2].Value + "[REDACTED]");
        redacted = PublicBody.Replace(redacted, "$1\"[REDACTED]\"");
        redacted = ApiKeyToken.Replace(redacted, "sk-[REDACTED]");
        return PrivateKeyBlock.Replace(redacted, "[REDACTED PRIVATE KEY]");
    }

    private static string RedactEmbeddedJson(string value)
    {
        var utf8 = Encoding.UTF8.GetBytes(value);
        using var output = new MemoryStream(utf8.Length);
        var position = 0;
        var scan = 0;
        var replaced = false;
        while (scan < utf8.Length)
        {
            if (utf8[scan] != (byte)'{' && utf8[scan] != (byte)'[')
            {
                scan++;
                continue;
            }
            try
            {
                var reader = new Utf8JsonReader(utf8.AsSpan(scan));
                using var document = JsonDocument.ParseValue(ref reader);
                var length = (int)reader.BytesConsumed;
                var node = JsonNode.Parse(document.RootElement.GetRawText());
                var redacted = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(RedactJsonNode(node)));
                output.Write(utf8.AsSpan(position, scan - position));
                output.Write(redacted);
                scan += length;
                position = scan;
                replaced = true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                scan++;
            }
        }
        if (!replaced) return value;
        output.Write(utf8.AsSpan(position));
        return Encoding.UTF8.GetString(output.ToArray());
    }

    /// <summary>Redact a structured value without trusting its nesting or JSON-string wrapper.</summary>
    public static JsonNode? RedactJsonNode(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (var name in obj.Select(pair => pair.Key).ToArray())
            {
                if (IsSensitive(name))
                {
                    obj[name] = "[redacted]";
                    continue;
                }
                var current = obj[name];
                var redacted = RedactJsonNode(current);
                if (!ReferenceEquals(current, redacted)) obj[name] = redacted;
            }
            return obj;
        }
        if (node is JsonArray array)
        {
            for (var index = 0; index < array.Count; index++)
            {
                var current = array[index];
                var redacted = RedactJsonNode(current);
                if (!ReferenceEquals(current, redacted)) array[index] = redacted;
            }
            return array;
        }
        if (node is JsonValue scalar && scalar.TryGetValue<string>(out var text)
            && !string.IsNullOrWhiteSpace(text))
        {
            var redacted = RedactText(text);
            return string.Equals(text, redacted, StringComparison.Ordinal)
                ? node
                : JsonValue.Create(redacted);
        }
        return node;
    }

    private static bool IsSensitive(string name) =>
        SensitiveNames.Contains(name.Replace("_", string.Empty).Replace("-", string.Empty));
}
