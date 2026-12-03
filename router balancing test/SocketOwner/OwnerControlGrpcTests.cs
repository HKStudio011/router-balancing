using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.SocketOwner.ControlPlane;
using RouterBalancing.SocketOwner.Generations;
using router_balancing_test.Keeper;
using router_balancing_test.Processes;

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

                Assert.Equal("current", uiStatus.ReleaseId);
                Assert.True(uiStatus.DispatchAllowed);
                Assert.True(updaterStatus.DispatchAllowed);
                Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
            }
        }
        finally
        {
            roleDirectory.Delete(recursive: true);
        }
    }
}
