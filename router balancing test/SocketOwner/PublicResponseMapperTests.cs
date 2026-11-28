using System.Text;
using Microsoft.AspNetCore.Http;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.SocketOwner.PublicHttp;

namespace router_balancing_test.SocketOwner;

/// <summary>Kiểm tra mapping từ internal frames sang public HTTP responses.</summary>
public sealed class PublicResponseMapperTests
{
    [Fact]
    public async Task AcceptedStreaming_CommitsEarlySseAndKeepAliveStaysAtLineBoundary()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var state = new PublicResponseState();

        await PublicResponseMapper.AcceptAsync(context, new Accepted { IsStream = true, Model = "m1" }, state);
        await PublicResponseMapper.KeepAliveAsync(context, state);

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("text/event-stream", context.Response.ContentType);
        Assert.Equal(": keep-alive\n\n", ReadBody(context));
        Assert.Equal(0, state.ContentBytes);
    }

    [Fact]
    public async Task AcceptedNonStreaming_DoesNotCreateSyntheticSuccess()
    {
        var context = new DefaultHttpContext();
        var state = new PublicResponseState();

        await PublicResponseMapper.AcceptAsync(context, new Accepted { IsStream = false, Model = "m1" }, state);

        Assert.False(state.Started);
        Assert.False(context.Response.HasStarted);
        Assert.Equal(string.Empty, ReadBody(context));
    }

    [Fact]
    public async Task NonStreamingFrames_WriteRealStatusAndBodyOnce()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var state = new PublicResponseState();
        await PublicResponseMapper.AcceptAsync(context, new Accepted { IsStream = false, Model = "m1" }, state);
        var frame = new ResponseFrame
        {
            Sequence = 1,
            ResponseStarted = new ResponseStarted { Status = 201, ContentType = "application/json" },
        };
        await PublicResponseMapper.WriteFrameAsync(context, frame, state);
        frame = new ResponseFrame
        {
            Sequence = 2,
            BodyChunk = new BodyChunk { Data = Google.Protobuf.ByteString.CopyFromUtf8("result") },
        };
        await PublicResponseMapper.WriteFrameAsync(context, frame, state);
        frame = new ResponseFrame
        {
            Sequence = 3,
            Terminal = new Terminal { Kind = TerminalKind.Completed, Status = 201 },
        };
        await PublicResponseMapper.WriteFrameAsync(context, frame, state);

        Assert.Equal(201, context.Response.StatusCode);
        Assert.Equal("result", ReadBody(context));
        Assert.Equal(6, state.ContentBytes);
        Assert.Equal(3UL, state.LastSequence);
    }

    private static string ReadBody(DefaultHttpContext context)
    {
        context.Response.Body.Position = 0;
        return new StreamReader(context.Response.Body, Encoding.UTF8).ReadToEnd();
    }
}
