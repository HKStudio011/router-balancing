using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using RouterBalancing.Core.Domain;

namespace RouterBalancing.Core.Providers;

/// <summary>Metadata cho request lỗi NVIDIA; không sao chép prompt, media hoặc credential.</summary>
internal static partial class NvidiaRequestDiagnostics
{
    private static readonly string[] KnownDetails =
    [
        "Invalid request",
        "input rejected by content safety screening",
        "content safety screening is temporarily unavailable",
    ];
    private static readonly string[] Efforts = ["none", "off", "minimal", "low", "medium", "high", "xhigh", "max", "ultra"];

    /// <summary>Tạo metadata có giới hạn; null khi không phải lỗi request thuộc NVIDIA NIM.</summary>
    public static string? Describe(Provider provider, string modelId, byte[] clientBody,
        byte[] upstreamBody, int status, byte[] errorBody, HttpResponseMessage response)
    {
        if (status < 400 || !NvidiaRequestProfile.IsApplicable(provider)) return null;
        var root = new JsonObject { ["status"] = status, ["model"] = new JsonObject { ["modelId"] = modelId } };
        root["request"] = CompareBodies(clientBody, upstreamBody, NvidiaRequestProfile.IsApplicable(provider));
        root["error"] = DescribeError(errorBody);
        var ids = new JsonObject();
        foreach (var name in new[] { "x-request-id", "NVCF-REQID" })
        {
            if (response.Headers.TryGetValues(name, out var values))
            {
                var value = values.FirstOrDefault() ?? string.Empty;
                if (value.Length <= 128 && Identifier().IsMatch(value)) ids[name] = value;
            }
        }
        if (ids.Count > 0) root["requestHeaders"] = ids;
        return root.ToJsonString();
    }

    private static JsonObject? CompareBodies(byte[] client, byte[] upstream, bool normalize)
    {
        var a = Parse(client);
        var b = Parse(upstream);
        if (a is null || b is null) return null;
        // Profile được áp trong factory, sau bước này; dùng cùng transformation, không sửa request đang gửi.
        var normalized = normalize ? NvidiaRequestProfile.StripToolMessageFields(b!.DeepClone()) as JsonObject : b;
        var result = new JsonObject { ["client"] = DescribeBody(a!), ["upstream"] = DescribeBody(normalized!) };
        var changed = new JsonArray();
        foreach (var name in a.Select(x => x.Key).Concat(b.Select(x => x.Key)).Distinct(StringComparer.Ordinal))
        {
            if (!JsonNode.DeepEquals(a[name], b[name])) changed.Add(name);
            if (changed.Count >= 32) break;
        }
        result["changedFields"] = changed;
        return result;
    }

    private static JsonObject? DescribeBody(JsonObject root)
    {
        var result = new JsonObject { ["fieldCount"] = root.Count };
        if (root["model"] is JsonValue model && model.TryGetValue<string>(out var id) && id.Length <= 256)
            result["model"] = id;
        if (root["messages"] is JsonArray messages)
        {
            var summary = new JsonObject { ["messageCount"] = messages.Count };
            var imageParts = 0;
            var toolMessages = 0;
            var extraToolFields = 0;
            foreach (var item in messages)
            {
                if (item is not JsonObject message) continue;
                var role = message["role"]?.GetValue<string>();
                var key = role switch { "system" => "system", "user" => "user", "assistant" => "assistant", "tool" => "tool", _ => "other" };
                summary[key] = summary[key]?.GetValue<int>() + 1 ?? 1;
                if (key == "tool")
                {
                    toolMessages++;
                    if (message.ContainsKey("name") || message.ContainsKey("tool_name")) extraToolFields++;
                }
                if (message["content"] is not JsonArray parts) continue;
                foreach (var part in parts)
                {
                    var type = part is JsonObject partObject && partObject["type"] is JsonValue typeValue
                        && typeValue.TryGetValue<string>(out var token) ? token : null;
                    switch (type)
                    {
                        case "text": summary["textParts"] = summary["textParts"]?.GetValue<int>() + 1 ?? 1; break;
                        case "image_url": imageParts++; break;
                        case "tool_result": summary["toolResultParts"] = summary["toolResultParts"]?.GetValue<int>() + 1 ?? 1; break;
                        default: summary["otherParts"] = summary["otherParts"]?.GetValue<int>() + 1 ?? 1; break;
                    }
                }
            }
            summary["imageParts"] = imageParts;
            summary["toolMessages"] = toolMessages;
            summary["toolMessagesWithExtraFields"] = extraToolFields;
            result["messageSummary"] = summary;
        }
        if (root["tools"] is JsonArray tools) result["toolCount"] = Math.Min(tools.Count, 1000);
        if (root["reasoning_effort"] is JsonValue effort && effort.TryGetValue<string>(out var level))
            result["reasoningEffort"] = Efforts.Contains(level, StringComparer.OrdinalIgnoreCase) ? level : "[other]";
        if (root["chat_template_kwargs"] is JsonObject kwargs && kwargs["enable_thinking"] is JsonValue enabled
            && enabled.TryGetValue<bool>(out var thinking)) result["enableThinking"] = thinking;
        return result;
    }

    private static JsonObject DescribeError(byte[] body)
    {
        var result = new JsonObject();
        var root = Parse(body) as JsonObject;
        if (root is null) { result["detail"] = "[unparseable]"; return result; }
        var error = root["error"] as JsonObject ?? root;
        string[] codes = ["invalid_value", "extra_forbidden", "invalid_request", "BadRequest", "Bad Request"];
        foreach (var name in new[] { "type", "code", "param" })
        {
            if (error[name] is not JsonValue value) continue;
            if (value.TryGetValue<int>(out _)) { result[name] = value.DeepClone(); continue; }
            if (!value.TryGetValue<string>(out var token)) continue;
            // Arbitrary identifiers may echo user content; only known error codes or a bounded field path are safe.
            bool knownCode = name == "code" && codes.Contains(token, StringComparer.Ordinal);
            string[] fields = ["model", "messages", "tools", "tool_choice", "reasoning_effort", "max_tokens",
                "response_format", "input", "content", "role", "type", "text", "image_url", "function", "arguments", "name"];
            bool fieldPath = name == "param" && token.Length <= 128 &&
                token.Split('.').All(segment => fields.Contains(segment, StringComparer.Ordinal) ||
                    (uint.TryParse(segment, out var segmentIndex) && segmentIndex < 1000000));
            if (knownCode || fieldPath)
                result[name] = token;
            else result[name] = "[other]";
        }
        // Free-text có thể sao chép prompt/tool output: chỉ ghi thông báo NVIDIA đã biết, không redact rồi coi là an toàn.
        foreach (var name in new[] { "detail", "message" })
        {
            if (error[name] is not JsonValue scalar || !scalar.TryGetValue<string>(out var detail)) continue;
            if (KnownDetails.Any(known => string.Equals(known, detail, StringComparison.OrdinalIgnoreCase)))
                result[name] = detail;
            else if (string.Equals(detail, "Unprocessable Entity", StringComparison.OrdinalIgnoreCase)
                || string.Equals(detail, "Bad Request", StringComparison.OrdinalIgnoreCase)) result[name] = detail;
            else result[name] = "[other]";
        }
        if (error["requestId"] is JsonValue requestId && requestId.TryGetValue<string>(out var id)
            && id.Length <= 128 && Guid.TryParse(id, out _)) result["requestId"] = id;
        return result;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.:-]*$")]
    private static partial Regex Identifier();

    private static JsonObject? Parse(byte[] body)
    {
        try { return JsonNode.Parse(body) as JsonObject; }
        catch (JsonException) { return null; }
    }

}
