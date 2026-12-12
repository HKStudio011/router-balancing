using System.Collections.Concurrent;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Keeper.Hosting;
using RouterBalancing.SocketOwner.Generations;

namespace router_balancing_test.SocketOwner;

/// <summary>Kiểm tra transport named-pipe HTTP/2 thật, không dùng TestServer.</summary>
public sealed class KeeperTransportTests
{
    [Fact]
    public async Task NamedPipeHandshake_UsesHttp2AndNegotiates()
    {
        var pipe = Guid.NewGuid().ToString("N");
        await using var app = KeeperGrpcHost.Build(pipe, services => services.AddSingleton<ProbeControlService>(),
            app => app.MapGrpcService<ProbeControlService>());
        await app.StartAsync();
        using var channel = KeeperChannelFactory.Create(pipe);
        var client = new KeeperControlService.KeeperControlServiceClient(channel);

        var response = await client.HandshakeAsync(new HandshakeRequest
        {
            ProtocolMajor = 1,
            GenerationId = Guid.NewGuid().ToString(),
            ReleaseId = "transport-test",
        });

        Assert.True(response.Compatible);
        Assert.Equal(1U, response.ProtocolMajor);
    }

    [Fact]
    public async Task ResponseStream_PreservesSequenceAndPropagatesCancellation()
    {
        var pipe = Guid.NewGuid().ToString("N");
        await using var app = KeeperGrpcHost.Build(pipe,
            services => services.AddSingleton(new ProbeRequestService(new ProbeRequestService.State())),
            app => app.MapGrpcService<ProbeRequestService>());
        await app.StartAsync();
        using var channel = KeeperChannelFactory.Create(pipe);
        var client = new KeeperRequestService.KeeperRequestServiceClient(channel);
        using var cts = new CancellationTokenSource();
        var call = client.Execute(Envelope("cancel-stream"), cancellationToken: cts.Token);

        Assert.True(await call.ResponseStream.MoveNext());
        Assert.Equal(0UL, call.ResponseStream.Current.Sequence);
        Assert.True(await call.ResponseStream.MoveNext());
        Assert.Equal(1UL, call.ResponseStream.Current.Sequence);
        cts.Cancel();

        var error = await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseStream.MoveNext());
        Assert.Equal(StatusCode.Cancelled, error.StatusCode);
    }

    [Theory]
    [InlineData(5 * 1024 * 1024)]
    [InlineData(RequestEnvelopeValidator.MaxBodyBytes)]
    public async Task Transport_PublicBodyWithinLimit_IsAccepted(int bodyBytes)
    {
        var pipe = Guid.NewGuid().ToString("N");
        var state = new ProbeRequestService.State();
        await using var app = KeeperGrpcHost.Build(pipe, services => services.AddSingleton(state),
            app => app.MapGrpcService<ProbeRequestService>(), detailedErrors: true);
        await app.StartAsync();
        using var channel = KeeperChannelFactory.Create(pipe);
        var client = new KeeperRequestService.KeeperRequestServiceClient(channel);
        var request = Envelope($"large-{bodyBytes}");
        request.Body = ByteString.CopyFrom(new byte[bodyBytes]);
        using var call = client.Execute(request);

        Assert.True(await call.ResponseStream.MoveNext());
        Assert.Equal(ResponseFrame.PayloadOneofCase.Accepted, call.ResponseStream.Current.PayloadCase);
        Assert.Equal($"large-{bodyBytes}", Assert.Single(state.Accepted));
    }

    [Fact]
    public async Task Transport_AllowsMoreThan100OutstandingRequests()
    {
        var pipe = Guid.NewGuid().ToString("N");
        var state = new ProbeRequestService.State();
        await using var app = KeeperGrpcHost.Build(pipe, services => services.AddSingleton(state),
            app => app.MapGrpcService<ProbeRequestService>(), detailedErrors: true);
        await app.StartAsync();
        using var channel = KeeperChannelFactory.Create(pipe);
        var client = new KeeperRequestService.KeeperRequestServiceClient(channel);
        var calls = Enumerable.Range(1, 105).Select(index => client.Execute(Envelope($"held-{index}"))).ToArray();

        for (var index = 0; index < calls.Length; index++)
        {
            try
            {
                var call = calls[index];
                Assert.True(await call.ResponseStream.MoveNext());
                Assert.Equal(ResponseFrame.PayloadOneofCase.Accepted, call.ResponseStream.Current.PayloadCase);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed accepting held-{index + 1}", ex);
            }
        }
        Assert.Equal(105, state.Accepted.Count);

        state.Release.TrySetResult();
        var remaining = calls.Select(async call =>
        {
            await foreach (var frame in call.ResponseStream.ReadAllAsync())
            {
                if (frame.PayloadCase == ResponseFrame.PayloadOneofCase.Terminal)
                    Assert.Equal(TerminalKind.Completed, frame.Terminal.Kind);
            }
        });
        await Task.WhenAll(remaining).WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static RequestEnvelope Envelope(string id) => new()
    {
        ProtocolMajor = 1,
        RequestId = id,
        GenerationId = Guid.NewGuid().ToString(),
        InternalAttempt = 1,
        Endpoint = RouterBalancing.Contracts.Keeper.V1.ProxyEndpoint.Chat,
        Priority = RouterBalancing.Contracts.Keeper.V1.RequestPriority.Normal,
        AdmissionOrder = 1,
        Body = ByteString.CopyFromUtf8("body"),
    };
}

internal sealed class ProbeControlService : KeeperControlService.KeeperControlServiceBase
{
    public override Task<HandshakeResponse> Handshake(HandshakeRequest request, ServerCallContext context) =>
        Task.FromResult(new HandshakeResponse { Compatible = true, ProtocolMajor = 1 });
}

internal sealed class ProbeRequestService : KeeperRequestService.KeeperRequestServiceBase
{
    internal sealed class State
    {
        internal readonly ConcurrentBag<string> Accepted = [];
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly State _state;
    public ProbeRequestService(State state) => _state = state;

    public override async Task Execute(RequestEnvelope request, IServerStreamWriter<ResponseFrame> responseStream,
        ServerCallContext context)
    {
        try
        {
            await ExecuteCore(request, responseStream, context);
        }
        catch (Exception)
        {
            throw;
        }
    }

    private async Task ExecuteCore(RequestEnvelope request, IServerStreamWriter<ResponseFrame> responseStream,
        ServerCallContext context)
    {
        _state.Accepted.Add(request.RequestId);
        await responseStream.WriteAsync(new ResponseFrame
        {
            RequestId = request.RequestId,
            Sequence = 0,
            Accepted = new Accepted { IsStream = true, Model = "probe" },
        });
        await responseStream.WriteAsync(new ResponseFrame
        {
            RequestId = request.RequestId,
            Sequence = 1,
            BodyChunk = new BodyChunk { Data = ByteString.CopyFromUtf8(request.RequestId) },
        });

        if (request.RequestId == "cancel-stream")
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken);
            return;
        }

        await _state.Release.Task.WaitAsync(context.CancellationToken);
        await responseStream.WriteAsync(new ResponseFrame
        {
            RequestId = request.RequestId,
            Sequence = 2,
            Terminal = new Terminal { Kind = TerminalKind.Completed, Status = 200 },
        });
    }
}
