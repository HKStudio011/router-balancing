using System.IO.Pipes;
using System.Net;
using System.Reflection;
using Grpc.Net.Client;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.SocketOwner.Generations;
using router_balancing_test.Keeper;

namespace router_balancing_test.Handoff;

public sealed class StreamingCallDisposalTests
{
    [Fact]
    public async Task Rollback_DisposesWithdrawnExecuteAttemptBeforeReplacement()
    {
        var oldUpstream = new GatedUpstream();
        var newUpstream = new GatedUpstream();
        await using var fixture = new Processes.HandoffProcessFixture(oldUpstream, newUpstream);
        await fixture.StartAsync();
        var tracking = new TrackingExecuteHandler();
        using var channel = CreateTrackingChannel(fixture.NewPipe, tracking);
        var generation = fixture.Registry.Get(fixture.NewGenerationId);
        SetField(generation, "<Channel>k__BackingField", channel);
        SetField(generation, "<Requests>k__BackingField",
            new KeeperRequestService.KeeperRequestServiceClient(channel));

        await fixture.Coordinator.CutoverAsync();
        using var response = await fixture.StreamClient.SendAsync(new HttpRequestMessage(HttpMethod.Post,
            "/v1/chat/completions")
        {
            Content = new StringContent(
                "{\"model\":\"m1\",\"messages\":[{\"role\":\"user\"}],\"stream\":true}",
                System.Text.Encoding.UTF8, "application/json"),
        }, HttpCompletionOption.ResponseHeadersRead);
        await fixture.Coordinator.RollbackAsync().WaitAsync(TimeSpan.FromSeconds(10));
        oldUpstream.Release();
        _ = await response.Content.ReadAsStringAsync();

        var withdrawnContent = Assert.Single(tracking.Contents);
        Assert.True(withdrawnContent.Disposed,
            "The response content of the withdrawn Execute attempt must be disposed before replacement.");
    }

    private static GrpcChannel CreateTrackingChannel(string pipeName, TrackingExecuteHandler tracking)
    {
        var handler = new SocketsHttpHandler
        {
            EnableMultipleHttp2Connections = true,
            ConnectCallback = async (_, cancellationToken) =>
            {
                var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await stream.ConnectAsync(cancellationToken);
                return stream;
            },
        };
        tracking.InnerHandler = handler;
        return GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = tracking,
            MaxReceiveMessageSize = KeeperTransportLimits.MessageBytes,
            MaxSendMessageSize = KeeperTransportLimits.MessageBytes,
        });
    }

    private static void SetField(object target, string name, object value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(target, value);

    private sealed class TrackingExecuteHandler : DelegatingHandler
    {
        public List<TrackingContent> Contents { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri?.AbsolutePath.EndsWith("/Execute", StringComparison.Ordinal) != true)
                return response;
            var content = new TrackingContent(response.Content);
            Contents.Add(content);
            var wrapped = new HttpResponseMessage(response.StatusCode)
            {
                Version = response.Version,
                ReasonPhrase = response.ReasonPhrase,
                RequestMessage = response.RequestMessage,
                Content = content,
            };
            foreach (var header in response.Headers) wrapped.Headers.TryAddWithoutValidation(header.Key, header.Value);
            foreach (var header in response.TrailingHeaders) wrapped.TrailingHeaders.TryAddWithoutValidation(header.Key, header.Value);
            return wrapped;
        }
    }

    private sealed class TrackingContent : HttpContent
    {
        private readonly HttpContent _inner;
        public bool Disposed { get; private set; }

        public TrackingContent(HttpContent inner)
        {
            _inner = inner;
            foreach (var header in inner.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => _inner.ReadAsStreamAsync();

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            _inner.CopyToAsync(stream);

        protected override bool TryComputeLength(out long length)
        {
            length = _inner.Headers.ContentLength ?? -1;
            return length >= 0;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
