using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Domain;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Storage;
using RouterBalancing.Keeper.Hosting;
using RouterBalancing.SocketOwner.ControlPlane;
using RouterBalancing.SocketOwner.Generations;
using router_balancing_test.SocketOwner;

namespace router_balancing_test.Contracts;

/// <summary>Kiểm tra authorization tại actual unary/streaming gRPC boundary và Owner roles.</summary>
public sealed class InternalAuthorizationTests
{
    [Fact]
    public async Task MissingCapability_UnaryAndStreaming_AreRejectedBeforeHandlers()
    {
        var (app, generationId, _, state) = await StartSecureAsync();
        await using (app)
        {
            using var channel = KeeperChannelFactory.Create(app.PipeName);
            var control = new KeeperControlService.KeeperControlServiceClient(channel);
            var requests = new KeeperRequestService.KeeperRequestServiceClient(channel);

            var unary = await Assert.ThrowsAsync<RpcException>(() => control.HandshakeAsync(
                Handshake(generationId)).ResponseAsync);
            var streaming = await Assert.ThrowsAsync<RpcException>(async () =>
                await requests.Execute(Envelope(generationId)).ResponseStream.MoveNext());

            Assert.Equal(StatusCode.Unauthenticated, unary.StatusCode);
            Assert.Equal(StatusCode.Unauthenticated, streaming.StatusCode);
            Assert.Empty(state.Accepted);
        }
    }

    [Fact]
    public async Task CorrectCapabilityAndGeneration_AllowsUnaryAndStreaming()
    {
        var (app, generationId, capability, state) = await StartSecureAsync();
        await using (app)
        {
            using var channel = KeeperChannelFactory.Create(app.PipeName, capability, generationId);
            var control = new KeeperControlService.KeeperControlServiceClient(channel);
            var requests = new KeeperRequestService.KeeperRequestServiceClient(channel);

            var handshake = await control.HandshakeAsync(Handshake(generationId));
            using var call = requests.Execute(Envelope(generationId));
            var accepted = await call.ResponseStream.MoveNext();

            Assert.True(handshake.Compatible);
            Assert.True(accepted);
            Assert.Single(state.Accepted);
            state.Release.TrySetResult();
            await foreach (var _ in call.ResponseStream.ReadAllAsync()) { }
        }
    }

    [Fact]
    public async Task StaleGeneration_CorrectCapability_IsPermissionDenied()
    {
        var (app, generationId, capability, _) = await StartSecureAsync();
        await using (app)
        {
            using var channel = KeeperChannelFactory.Create(app.PipeName, capability, Guid.NewGuid());
            var control = new KeeperControlService.KeeperControlServiceClient(channel);

            var error = await Assert.ThrowsAsync<RpcException>(() => control.HandshakeAsync(
                Handshake(generationId)).ResponseAsync);

            Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
        }
    }

    [Fact]
    public void ElevatedUpdaterRole_CannotActivateOwnerGeneration()
    {
        var epoch = Guid.NewGuid();
        var updater = new OwnerRoleConnection(OwnerRole.Updater, "owner", epoch, "capability");

        var activate = Assert.Throws<RpcException>(() => OwnerControlAuthorization.Authorize(
            updater, epoch, OwnerOperation.ActivateGeneration));
        OwnerControlAuthorization.Authorize(updater, epoch, OwnerOperation.PrepareHandoff);

        Assert.Equal(StatusCode.PermissionDenied, activate.StatusCode);
        Assert.DoesNotContain("capability", activate.Message);
    }

    [Fact]
    public void LogEntry_RedactsCapabilityApiKeyAndPublicBody()
    {
        using var database = new TestDb();
        DbInitializer.Initialize(database.CreateFactory());
        using var log = new LogService(database.CreateFactory());
        LogEntry? captured = null;
        log.LogAdded += entry => captured = entry;

        log.Error("x-router-capability=cap-secret; Authorization: Bearer sk-live-secret",
            new InvalidOperationException("{\"messages\":[{\"content\":\"private-body\"}]}"));

        Assert.NotNull(captured);
        Assert.DoesNotContain("cap-secret", captured.Message);
        Assert.DoesNotContain("sk-live-secret", captured.Details);
        Assert.DoesNotContain("private-body", captured.Details);
        Assert.Contains("[REDACTED]", captured.Message);
    }

    private static async Task<(SecureApp App, Guid GenerationId, string Capability,
        ProbeRequestService.State State)> StartSecureAsync()
    {
        var generationId = Guid.NewGuid();
        var pipeName = generationId.ToString("N");
        var capability = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var bootstrap = new GenerationBootstrap(pipeName, generationId, capability, DateTime.UtcNow.Ticks);
        var state = new ProbeRequestService.State();
        var builder = WebApplication.CreateSlimBuilder();
        KeeperGrpcHost.ConfigureBuilder(builder, pipeName, bootstrap: bootstrap);
        builder.Services.AddSingleton<ProbeControlService>();
        builder.Services.AddSingleton(state);
        var app = builder.Build();
        app.MapGrpcService<ProbeControlService>();
        app.MapGrpcService<ProbeRequestService>();
        await app.StartAsync();
        return (new SecureApp(app, pipeName), generationId, capability, state);
    }

    private static HandshakeRequest Handshake(Guid generationId) => new()
    {
        ProtocolMajor = 1,
        GenerationId = generationId.ToString(),
        ReleaseId = "authorization-test",
    };

    private static RequestEnvelope Envelope(Guid generationId) => new()
    {
        ProtocolMajor = 1,
        RequestId = "authorized-request",
        GenerationId = generationId.ToString(),
        InternalAttempt = 1,
        Endpoint = ProxyEndpoint.Chat,
        Priority = RequestPriority.Normal,
        AdmissionOrder = 1,
        Body = ByteString.CopyFromUtf8("body"),
    };

    internal sealed class SecureApp(WebApplication app, string pipeName) : IAsyncDisposable
    {
        internal string PipeName { get; } = pipeName;
        public async ValueTask DisposeAsync() => await app.DisposeAsync();
    }
}
