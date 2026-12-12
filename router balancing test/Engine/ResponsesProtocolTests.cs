using System.Text;
using System.Text.Json;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Engine;

namespace router_balancing_test.Engine;

public class ResponsesProtocolTests
{
    private static IProxyProtocol Protocol => ProxyProtocols.Responses;

    private static byte[] B(string json) => Encoding.UTF8.GetBytes(json);

    [Theory]
    [InlineData("""{"input":"hi"}""")]
    [InlineData("""{"model":123,"input":"hi"}""")]
    [InlineData("""{"model":"","input":"hi"}""")]
    [InlineData("[1,2]")]
    [InlineData("null")]
    public void Validate_WhenModelMissing_Returns400Message(string json)
    {
        // Root non-object cũng rơi vào nhánh này — TryGetProperty ném nếu không chặn trước
        var result = Protocol.Validate(B(json));

        Assert.False(result.IsValid);
        Assert.Null(result.ModelId);
        Assert.Equal("Missing required parameter: 'model'.", result.ErrorMessage);
        Assert.Equal("model", result.ErrorParam);
    }

    [Theory]
    [InlineData("""{"model":"gpt-4o"}""")]
    [InlineData("""{"model":"gpt-4o","input":null}""")]
    [InlineData("""{"model":"gpt-4o","input":""}""")]
    [InlineData("""{"model":"gpt-4o","input":[]}""")]
    public void Validate_WhenInputMissing_Returns400ForInput(string json)
    {
        var result = Protocol.Validate(B(json));

        Assert.False(result.IsValid);
        Assert.Equal("Missing required parameter: 'input'.", result.ErrorMessage);
        Assert.Equal("input", result.ErrorParam);
    }

    [Theory]
    [InlineData("""{"model":"gpt-4o","input":42}""")]
    [InlineData("""{"model":"gpt-4o","input":true}""")]
    [InlineData("""{"model":"gpt-4o","input":{"text":"hi"}}""")]
    public void Validate_WhenInputNumber_Returns400ForInput(string json)
    {
        var result = Protocol.Validate(B(json));

        Assert.False(result.IsValid);
        Assert.Equal("Missing required parameter: 'input'.", result.ErrorMessage);
        Assert.Equal("input", result.ErrorParam);
    }

    [Fact]
    public void Validate_WhenInputString_AcceptsAndReadsStreamLiteralTrueOnly()
    {
        var streamOn = Protocol.Validate(B("""{"model":"gpt-4o","input":"hi","stream":true}"""));

        Assert.True(streamOn.IsValid);
        Assert.Equal("gpt-4o", streamOn.ModelId);
        Assert.True(streamOn.IsStream);

        foreach (var json in new[]
        {
            """{"model":"gpt-4o","input":"hi","stream":"1"}""",
            """{"model":"gpt-4o","input":"hi","stream":"TRUE"}""",
            """{"model":"gpt-4o","input":"hi","stream":1}""",
        })
        {
            var off = Protocol.Validate(B(json));

            Assert.True(off.IsValid);
            Assert.False(off.IsStream);
        }
    }

    [Fact]
    public void Validate_WhenInputArrayNonEmpty_Accepts()
    {
        // input dạng array of items + field phụ trợ (tools/reasoning) — opaque, không kiểm nội dung
        var result = Protocol.Validate(B(
            """{"model":"gpt-4o","input":[{"role":"user","content":"hi"}],"tools":[{"type":"web_search"}],"reasoning":{"effort":"low"},"max_output_tokens":100}"""));

        Assert.True(result.IsValid);
        Assert.Equal("gpt-4o", result.ModelId);
        Assert.False(result.IsStream);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("")]
    public void Validate_WhenInvalidJson_ReturnsInvalidJson(string json)
    {
        var result = Protocol.Validate(B(json));

        Assert.False(result.IsValid);
        Assert.Equal("Invalid JSON body", result.ErrorMessage);
        Assert.Null(result.ErrorParam);
    }

    [Fact]
    public void PrepareUpstreamBody_SwapsModelInjectsNothingElse()
    {
        var body = B("""{"model":"my-combo","input":"hi","stream":true}""");

        var (rewritten, expectsUsage) = Protocol.PrepareUpstreamBody(body, "gpt-4o-real", ProviderType.OpenAI);

        // Responses API LUÔN kèm usage ở object terminal → ExpectsUsage=true để caller
        // log Debug khi 2xx không trích được usage (spec v1-responses §6)
        Assert.True(expectsUsage);
        using var doc = JsonDocument.Parse(rewritten);
        Assert.Equal("gpt-4o-real", doc.RootElement.GetProperty("model").GetString());
        // ...nhưng cấm inject stream_options — upstream không nhận field đó (spec §4.2)
        Assert.False(doc.RootElement.TryGetProperty("stream_options", out _));
        Assert.Equal("hi", doc.RootElement.GetProperty("input").GetString());
        Assert.True(doc.RootElement.GetProperty("stream").GetBoolean());
    }

    // ─── TeeAsync: parse usage/TTFT non-stream + SSE (spec v1-responses §4.3/§4.4) ───

    [Fact]
    public async Task Tee_NonStreamJson_ExtractsUsageAndResponseBody()
    {
        const string json = """{"id":"resp_1","status":"completed","usage":{"input_tokens":11,"output_tokens":7}}""";
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None);

        Assert.Equal(json, Encoding.UTF8.GetString(dest.ToArray()));   // byte-forward giữ nguyên
        Assert.NotNull(result.Usage);
        Assert.Equal(11, result.Usage.PromptTokens);                   // input_tokens → PromptTokens
        Assert.Equal(7, result.Usage.CompletionTokens);                // output_tokens → CompletionTokens
        Assert.Equal(json, result.ResponseBody);
        Assert.Null(result.FirstTokenAt);                              // non-stream: không có token đầu
    }

    [Fact]
    public async Task Tee_NonStreamJson_UsageOutOfRange_IsIgnoredWithoutChangingBytes()
    {
        const string json = """{"id":"resp_1","status":"completed","usage":{"input_tokens":2147483648,"output_tokens":7}}""";
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None);

        Assert.Null(result.Usage);
        Assert.Equal(json, Encoding.UTF8.GetString(dest.ToArray()));
    }

    [Fact]
    public async Task Tee_Stream_UsageOutOfRange_IsIgnoredWithoutChangingBytes()
    {
        const string sse =
            "event: response.completed\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"status\":\"completed\",\"usage\":{\"input_tokens\":2147483648,\"output_tokens\":7}}}\n\n";
        using var content = new StringContent(sse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None);

        Assert.Null(result.Usage);
        Assert.Equal(sse, Encoding.UTF8.GetString(dest.ToArray()));
    }

    [Fact]
    public async Task Tee_NonStreamJson_NoUsage_FailsOpen()
    {
        const string json = """{"id":"resp_1","status":"completed"}""";
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None);

        Assert.Null(result.Usage);
        Assert.Equal(json, Encoding.UTF8.GetString(dest.ToArray()));
        Assert.Equal(json, result.ResponseBody);
    }

    // SSE chuẩn Responses API: cặp `event:`/`data:` phân cách bởi dòng trống, kèm comment keep-alive.
    private const string CompletedSse =
        "event: response.created\n" +
        "data: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_1\",\"status\":\"in_progress\"}}\n\n" +
        ": keep-alive\n\n" +
        "event: response.output_text.delta\n" +
        "data: {\"type\":\"response.output_text.delta\",\"output_index\":0,\"content_index\":0,\"delta\":\"Hello\"}\n\n" +
        "event: response.output_text.done\n" +
        "data: {\"type\":\"response.output_text.done\",\"text\":\"Hello world\"}\n\n" +
        "event: response.completed\n" +
        "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"status\":\"completed\",\"usage\":{\"input_tokens\":11,\"output_tokens\":7}}}\n\n";

    [Fact]
    public async Task Tee_Stream_UsageFromCompletedEvent()
    {
        using var content = new StringContent(CompletedSse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None);

        Assert.Equal(CompletedSse, Encoding.UTF8.GetString(dest.ToArray()));
        Assert.NotNull(result.Usage);
        Assert.Equal(11, result.Usage.PromptTokens);
        Assert.Equal(7, result.Usage.CompletionTokens);
        Assert.NotNull(result.FirstTokenAt);   // có output_text.delta trước completed → TTFT phải có
    }

    [Fact]
    public async Task Tee_Stream_FirstOutputTextDeltaSetsFirstToken()
    {
        // Chỉ có delta, không có .done — bản thân event delta phải thiết lập TTFT (spec §4.4)
        const string sse =
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Hi\"}\n\n";
        using var content = new StringContent(sse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var before = DateTimeOffset.UtcNow;
        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None);
        var after = DateTimeOffset.UtcNow;

        Assert.NotNull(result.FirstTokenAt);
        Assert.InRange(result.FirstTokenAt!.Value, before, after);
    }

    [Fact]
    public async Task Tee_Stream_MalformedEventDataJson_FailsOpen()
    {
        const string sse =
            "event: response.output_text.delta\n" +
            "data: {sai\n\n" +
            "event: response.completed\n" +
            "data: {cũng sai\n\n";
        using var content = new StringContent(sse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None);

        Assert.Null(result.Usage);
        Assert.Equal(sse, Encoding.UTF8.GetString(dest.ToArray()));   // dest vẫn nhận đủ byte
    }

    [Fact]
    public async Task Tee_Stream_ReasoningOnly_NoTtftButUsage()
    {
        // reasoning_summary delta KHÔNG phải output_text delta → TTFT null, usage vẫn đọc (spec §4.4/§8)
        const string sse =
            "event: response.created\n" +
            "data: {\"type\":\"response.created\"}\n\n" +
            "event: response.reasoning_summary_text.delta\n" +
            "data: {\"type\":\"response.reasoning_summary_text.delta\",\"delta\":\"thinking...\"}\n\n" +
            "event: response.completed\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"usage\":{\"input_tokens\":4,\"output_tokens\":9}}}\n\n";
        using var content = new StringContent(sse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None);

        Assert.Null(result.FirstTokenAt);
        Assert.NotNull(result.Usage);
        Assert.Equal(4, result.Usage.PromptTokens);
        Assert.Equal(9, result.Usage.CompletionTokens);
    }

    [Fact]
    public async Task Tee_Stream_IncompleteEvent_UsageRead()
    {
        // response.incomplete (cutoff vì max_output_tokens) vẫn best-effort đọc usage (spec §4.4)
        const string sse =
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n\n" +
            "event: response.incomplete\n" +
            "data: {\"type\":\"response.incomplete\",\"response\":{\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"max_output_tokens\"},\"usage\":{\"input_tokens\":5,\"output_tokens\":3}}}\n\n";
        using var content = new StringContent(sse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None);

        Assert.NotNull(result.Usage);
        Assert.Equal(5, result.Usage.PromptTokens);
        Assert.Equal(3, result.Usage.CompletionTokens);
    }

    [Fact]
    public async Task Tee_Stream_FailedEvent_UsageRead()
    {
        // response.failed (terminal do upstream báo lỗi) vẫn best-effort đọc usage — mirror
        // case response.incomplete (spec §4.4)
        const string sse =
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n\n" +
            "event: response.failed\n" +
            "data: {\"type\":\"response.failed\",\"response\":{\"status\":\"failed\",\"error\":{\"code\":\"server_error\"},\"usage\":{\"input_tokens\":6,\"output_tokens\":2}}}\n\n";
        using var content = new StringContent(sse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None);

        Assert.NotNull(result.Usage);
        Assert.Equal(6, result.Usage.PromptTokens);
        Assert.Equal(2, result.Usage.CompletionTokens);
    }

    [Fact]
    public async Task Tee_Stream_CrlfBlankLineEndsEvent()
    {
        // SSE CRLF: dòng trống tới parser là "\r" — phải reset event name, nếu không data:
        // phía sau vẫn bị gán cho event terminal trước đó và ghi đè usage (regression)
        const string sse =
            "event: response.completed\r\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"usage\":{\"input_tokens\":11,\"output_tokens\":7}}}\r\n" +
            "\r\n" +
            "data: {\"response\":{\"usage\":{\"input_tokens\":99,\"output_tokens\":99}}}\r\n" +
            "\r\n";
        using var content = new StringContent(sse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None);

        Assert.NotNull(result.Usage);
        Assert.Equal(11, result.Usage.PromptTokens);   // data sau dòng trống KHÔNG được parse cho response.completed
        Assert.Equal(7, result.Usage.CompletionTokens);
        Assert.Equal(sse, Encoding.UTF8.GetString(dest.ToArray()));
    }

    [Fact]
    public async Task Tee_Stream_BodyCappedAt64KWithMarker()
    {
        var bigDelta = new string('x', 70 * 1024);
        var sse = "event: response.output_text.delta\n" +
                  "data: {\"type\":\"response.output_text.delta\",\"delta\":\"" + bigDelta + "\"}\n\n";
        using var content = new StringContent(sse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None);

        Assert.NotNull(result.ResponseBody);
        Assert.True(result.ResponseBody.Length <= 64 * 1024 + "[truncated]".Length,
            $"ResponseBody.Length = {result.ResponseBody.Length} vượt cap 64KB + marker");
        Assert.EndsWith("[truncated]", result.ResponseBody);
        Assert.Equal(result.ResponseBody.IndexOf("[truncated]", StringComparison.Ordinal),
                     result.ResponseBody.LastIndexOf("[truncated]", StringComparison.Ordinal)); // marker đúng 1 lần
        Assert.Equal(sse, Encoding.UTF8.GetString(dest.ToArray()));   // client vẫn nhận đủ byte
    }

    // ─── TeeAsync: captureCompletion cho dataset export (spec dataset §7.3/§7.5) ───

    [Fact]
    public async Task Tee_Sse_CaptureCompletion_CompletionJsonIsTerminalResponseObject()
    {
        // CompletionJson phải là object `response` lồng trong data terminal (có output + usage),
        // KHÔNG phải envelope event — builder (§7.5) map thẳng từ `output`, nhận envelope là hỏng shape.
        const string sse =
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"output_index\":0,\"content_index\":0,\"delta\":\"Hello\"}\n\n" +
            "event: response.completed\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"Hello world\"}]}],\"usage\":{\"input_tokens\":11,\"output_tokens\":7}}}\n\n";
        using var content = new StringContent(sse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None, captureCompletion: true);

        Assert.Equal(sse, Encoding.UTF8.GetString(dest.ToArray()));   // bật capture vẫn byte-forward nguyên vẹn
        Assert.NotNull(result.CompletionJson);
        using var doc = JsonDocument.Parse(result.CompletionJson!);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        Assert.True(doc.RootElement.TryGetProperty("output", out var output));
        Assert.Equal(JsonValueKind.Array, output.ValueKind);
        Assert.True(doc.RootElement.TryGetProperty("usage", out _));
        Assert.False(doc.RootElement.TryGetProperty("response", out _));   // không phải envelope event
        Assert.True(result.CompletionComplete);
    }

    [Fact]
    public async Task Tee_Sse_CompletedFalseWhenTerminalIncomplete()
    {
        // Terminal response.incomplete (vd. cutoff max_output_tokens) → completion dở dang,
        // builder phải bỏ record qua CompletionComplete=false chứ không train trên output cụt.
        const string sse =
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n\n" +
            "event: response.incomplete\n" +
            "data: {\"type\":\"response.incomplete\",\"response\":{\"status\":\"incomplete\",\"usage\":{\"input_tokens\":5,\"output_tokens\":3}}}\n\n";
        using var content = new StringContent(sse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None, captureCompletion: true);

        Assert.False(result.CompletionComplete);
    }

    [Fact]
    public async Task Tee_Sse_CaptureCompletion_False_LeavesCompletionJsonNull()
    {
        // Export tắt (mặc định) → không completion, hành vi cũ giữ nguyên từng byte.
        using var content = new StringContent(CompletedSse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None);

        Assert.Null(result.CompletionJson);
        Assert.Equal(CompletedSse, Encoding.UTF8.GetString(dest.ToArray()));
    }

    [Fact]
    public async Task Tee_NonStreamJson_CaptureCompletion_True_ReturnsBodyAsCompletionJson()
    {
        // Non-stream: body JSON chính là object response — không cần extract như đường SSE.
        // Không có completion thì request non-stream responses bật export bị sink bỏ (Empty)
        // dù upstream trả 2xx hợp lệ (gap review Task 6).
        const string json = """{"id":"resp_1","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Hello"}]}],"usage":{"input_tokens":11,"output_tokens":7}}""";
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None, captureCompletion: true);

        Assert.Equal(json, result.CompletionJson);   // nguyên thân body, không cắt (mirror chat non-stream)
        Assert.True(result.CompletionComplete);      // non-stream 2xx = completion đầy đủ
        Assert.Equal(json, Encoding.UTF8.GetString(dest.ToArray()));   // byte-forward giữ nguyên
    }

    [Fact]
    public async Task Tee_NonStreamJson_CaptureCompletion_False_LeavesCompletionJsonNull()
    {
        // Export tắt (mặc định) → không completion, hành vi cũ giữ nguyên từng byte.
        const string json = """{"id":"resp_1","status":"completed"}""";
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None);

        Assert.Null(result.CompletionJson);
        Assert.Equal(json, Encoding.UTF8.GetString(dest.ToArray()));
    }

    // ─── AggregateSseAsync: forced-stream fingerprint → JSON non-stream (OpenCode gate) ───

    [Fact]
    public async Task Aggregate_Stream_ExtractsTerminalResponseAsJson()
    {
        // Client non-stream nhưng upstream trả SSE (fingerprint force stream) —
        // object response trong response.completed là JSON non-stream (spec §4.3)
        using var content = new StringContent(CompletedSse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var result = await Protocol.AggregateSseAsync(content, dest, CancellationToken.None);

        var written = Encoding.UTF8.GetString(dest.ToArray());
        Assert.Equal(result.ResponseBody, written);
        using var doc = JsonDocument.Parse(written);
        Assert.Equal("resp_1", doc.RootElement.GetProperty("id").GetString());
        Assert.Equal("completed", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(11, doc.RootElement.GetProperty("usage").GetProperty("input_tokens").GetInt32());
        Assert.Equal(7, doc.RootElement.GetProperty("usage").GetProperty("output_tokens").GetInt32());
        Assert.NotNull(result.Usage);
        Assert.NotNull(result.FirstTokenAt);
    }

    [Fact]
    public async Task Tee_Stream_EofWithoutTerminal_SetsEndedWithoutTerminal()
    {
        const string sse =
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Hi\"}\n\n";
        using var content = new StringContent(sse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var result = await Protocol.TeeAsync(content, dest, CancellationToken.None);

        Assert.True(result.EndedWithoutTerminal);
        Assert.Equal(sse, Encoding.UTF8.GetString(dest.ToArray()));
    }

    [Fact]
    public async Task Aggregate_Stream_NoTerminalEvent_ThrowsBeforeWriting()
    {
        const string sse =
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Hi\"}\n\n";
        using var content = new StringContent(sse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var error = await Assert.ThrowsAsync<UpstreamDiedBeforeContentException>(() =>
            Protocol.AggregateSseAsync(content, dest, CancellationToken.None));

        Assert.IsType<UpstreamTruncatedException>(error.InnerException);
        Assert.Equal(0, dest.Length);
    }

    [Fact]
    public async Task Aggregate_Stream_IncompleteTerminal_WritesResponseObject()
    {
        const string sse =
            "event: response.incomplete\n" +
            "data: {\"type\":\"response.incomplete\",\"response\":{\"id\":\"resp_cut\",\"status\":\"incomplete\",\"usage\":{\"input_tokens\":5,\"output_tokens\":3}}}\n\n";
        using var content = new StringContent(sse, Encoding.UTF8, "text/event-stream");
        using var dest = new MemoryStream();

        var result = await Protocol.AggregateSseAsync(content, dest, CancellationToken.None);

        using var document = JsonDocument.Parse(result.ResponseBody!);
        Assert.Equal("resp_cut", document.RootElement.GetProperty("id").GetString());
        Assert.Equal("incomplete", document.RootElement.GetProperty("status").GetString());
        Assert.Equal(result.ResponseBody, Encoding.UTF8.GetString(dest.ToArray()));
    }
}
