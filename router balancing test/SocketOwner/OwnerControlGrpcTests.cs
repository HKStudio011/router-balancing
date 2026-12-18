using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.SocketOwner.ControlPlane;
using RouterBalancing.SocketOwner.Generations;
using RouterBalancing.SocketOwner.Handoff;
using router_balancing_test.Keeper;
using router_balancing_test.Processes;
using KeeperControlGrpc = RouterBalancing.Contracts.Keeper.V1.KeeperControlService;

namespace router_balancing_test.SocketOwner;

/// <summary>Kiểm tra remote Owner control qua named pipe và role authorization.</summary>
public sealed class OwnerControlGrpcTests
{
    [Fact]
    public async Task RemoteRoles_CanReadButUiCannotPrepareHandoff()
    {
        await using var fixture = new HandoffProcessFixture(new GatedUpstream(), new GatedUpstream());
        await fixture.StartAsync();
        var pipe = Guid.NewGuid().ToString("N");
        var roleDirectory = Directory.CreateTempSubdirectory("rb-owner-roles-");
        try
        {
            var bootstrap = new OwnerRoleBootstrap(roleDirectory.FullName);
            var roles = new Dictionary<OwnerRole, OwnerRoleConnection>
            {
                [OwnerRole.Ui] = await bootstrap.IssueAsync(OwnerRole.Ui, pipe),
                [OwnerRole.Updater] = await bootstrap.IssueAsync(OwnerRole.Updater, pipe),
            };
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseNamedPipes(options => options.CurrentUserOnly = true);
            builder.WebHost.ConfigureKestrel(options => options.ListenNamedPipe(pipe,
                listen => listen.Protocols = HttpProtocols.Http2));
            builder.Services.AddSingleton<IReadOnlyDictionary<OwnerRole, OwnerRoleConnection>>(roles);
            builder.Services.AddSingleton<OwnerRoleAuthorizationInterceptor>();
            builder.Services.AddGrpc(options => options.Interceptors.Add<OwnerRoleAuthorizationInterceptor>());
            builder.Services.AddSingleton(new RouterBalancing.SocketOwner.ControlPlane.OwnerControlService(
                fixture.Registry, fixture.Coordinator));
            builder.Services.AddSingleton(new GenerationUpdateService(fixture.Registry,
                fixture.Coordinator, new GenerationProcessRegistry()));
            var app = builder.Build();
            app.MapGrpcService<OwnerControlGrpcService>();
            await app.StartAsync();
            await using (app)
            {
                using var ui = new OwnerControlGrpcClient(roles[OwnerRole.Ui]);
                using var updater = new OwnerControlGrpcClient(roles[OwnerRole.Updater]);

                var uiStatus = await ui.GetStatusAsync();
                var updaterStatus = await updater.GetStatusAsync();
                var error = await Assert.ThrowsAsync<RpcException>(() => ui.PrepareHandoffAsync(
                    new PrepareHandoffRequest()));
                var cancelError = await Assert.ThrowsAsync<RpcException>(() => ui.CancelHandoffAsync());
                var updaterCancel = await updater.CancelHandoffAsync();

                Assert.Equal(StatusCode.PermissionDenied, cancelError.StatusCode);
                Assert.False(updaterCancel.Accepted);
                Assert.Equal("current", uiStatus.ReleaseId);
                Assert.True(uiStatus.DispatchAllowed);
                Assert.True(updaterStatus.DispatchAllowed);
                Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
                await fixture.Coordinator.CutoverAsync();
                await fixture.Coordinator.RollbackAsync();
                var aborted = await updater.GetHandoffAsync();
                Assert.Equal("Aborted", aborted.State);
                Assert.Equal(fixture.NewGenerationId.ToString(), aborted.New.GenerationId);
            }
        }
        finally
        {
            roleDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ClientCancellation_PropagatesThroughOwnerToKeeper()
    {
        var keeperPipe = Guid.NewGuid().ToString("N");
        var ownerPipe = Guid.NewGuid().ToString("N");
        var roleDirectory = Directory.CreateTempSubdirectory("rb-owner-roles-");
        using var blocking = new BlockingKeeperControl();
        using var registry = new GenerationClientRegistry();
        try
        {
            var keeperBuilder = WebApplication.CreateSlimBuilder();
            keeperBuilder.WebHost.UseNamedPipes(options => options.CurrentUserOnly = true);
            keeperBuilder.WebHost.ConfigureKestrel(options => options.ListenNamedPipe(keeperPipe,
                listen => listen.Protocols = HttpProtocols.Http2));
            keeperBuilder.Services.AddGrpc();
            keeperBuilder.Services.AddSingleton(blocking);
            var keeper = keeperBuilder.Build();
            keeper.MapGrpcService<BlockingKeeperControl>();
            await keeper.StartAsync();
            await using (keeper)
            {
                await registry.RegisterAsync(Guid.NewGuid(), keeperPipe);
                var bootstrap = new OwnerRoleBootstrap(roleDirectory.FullName);
                var roles = new Dictionary<OwnerRole, OwnerRoleConnection>
                {
                    [OwnerRole.Ui] = await bootstrap.IssueAsync(OwnerRole.Ui, ownerPipe),
                };
                var ownerBuilder = WebApplication.CreateSlimBuilder();
                ownerBuilder.WebHost.UseNamedPipes(options => options.CurrentUserOnly = true);
                ownerBuilder.WebHost.ConfigureKestrel(options => options.ListenNamedPipe(ownerPipe,
                    listen => listen.Protocols = HttpProtocols.Http2));
                ownerBuilder.Services.AddSingleton<IReadOnlyDictionary<OwnerRole, OwnerRoleConnection>>(roles);
                ownerBuilder.Services.AddSingleton<OwnerRoleAuthorizationInterceptor>();
                ownerBuilder.Services.AddGrpc(options => options.Interceptors.Add<OwnerRoleAuthorizationInterceptor>());
                ownerBuilder.Services.AddSingleton(new RouterBalancing.SocketOwner.ControlPlane.OwnerControlService(
                    registry));
                ownerBuilder.Services.AddSingleton(new GenerationUpdateService(registry,
                    new GenerationHandoffCoordinator(registry), new GenerationProcessRegistry()));
                var owner = ownerBuilder.Build();
                owner.MapGrpcService<OwnerControlGrpcService>();
                await owner.StartAsync();
                await using (owner)
                {
                    using var ui = new OwnerControlGrpcClient(roles[OwnerRole.Ui]);
                    using var cancellation = new CancellationTokenSource();
                    var pending = ui.GetStatusAsync(cancellation.Token);
                    await blocking.Started.WaitAsync(TimeSpan.FromSeconds(2));
                    await cancellation.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

                    var propagated = await Task.WhenAny(blocking.Cancelled,
                        Task.Delay(TimeSpan.FromMilliseconds(500)));
                    Assert.Same(blocking.Cancelled, propagated);
                }
            }
        }
        finally
        {
            blocking.Release();
            roleDirectory.Delete(recursive: true);
        }
    }

    private sealed class BlockingKeeperControl : KeeperControlGrpc.KeeperControlServiceBase, IDisposable
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _cleanup = new();

        internal Task Started => _started.Task;
        internal Task Cancelled => _cancelled.Task;

        public override Task<HandshakeResponse> Handshake(HandshakeRequest request, ServerCallContext context) =>
            Task.FromResult(new HandshakeResponse
            {
                Compatible = true,
                ProtocolMajor = 1,
                ProtocolMinor = 0,
                Capabilities = { "execute" },
            });

        public override Task<GenerationStatus> Reactivate(HandoffCommand request, ServerCallContext context) =>
            Task.FromResult(new GenerationStatus
            {
                GenerationId = request.GenerationId,
                State = GenerationStatus.Types.State.Active,
                ReadyForIngress = true,
                DispatchAllowed = true,
            });

        public override async Task<GenerationStatus> GetStatus(StatusRequest request, ServerCallContext context)
        {
            _started.TrySetResult();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                context.CancellationToken, _cleanup.Token);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
            }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            {
                _cancelled.TrySetResult();
                throw;
            }

            throw new InvalidOperationException("The blocking Keeper status call completed unexpectedly.");
        }

        internal void Release() => _cleanup.Cancel();
        public void Dispose() => _cleanup.Dispose();
    }
}
