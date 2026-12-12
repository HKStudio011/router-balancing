using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RouterBalancing.Keeper.Hosting;

/// <summary>Tạo Kestrel gRPC host trên named pipe với protocol/buffers hữu hạn.</summary>
public static class KeeperGrpcHost
{
    /// <summary>Buffer tối đa mỗi chiều trước khi transport áp backpressure.</summary>
    public const int TransportBufferBytes = 4 * 1024 * 1024;

    /// <summary>Cấu hình builder sẵn có với cùng named-pipe/HTTP2 policy của production host.</summary>
    public static WebApplicationBuilder ConfigureBuilder(WebApplicationBuilder builder, string pipeName,
        bool detailedErrors = false, Contracts.Keeper.V1.GenerationBootstrap? bootstrap = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Keeper named-pipe hosting is supported only on Windows.");

        builder.Logging.ClearProviders();
        builder.WebHost.UseNamedPipes(options =>
        {
            options.CurrentUserOnly = true;
            options.MaxReadBufferSize = TransportBufferBytes;
            options.MaxWriteBufferSize = TransportBufferBytes;
        });
        builder.WebHost.ConfigureKestrel(options =>
        {
            // Giới hạn hữu hạn tương ứng Holding cap; không dùng transport làm queue vô hạn.
            options.Limits.MaxRequestBodySize = Contracts.Keeper.V1.KeeperTransportLimits.MessageBytes;
            options.Limits.Http2.MaxStreamsPerConnection = 256;
            options.ListenNamedPipe(pipeName, listen => listen.Protocols = HttpProtocols.Http2);
        });
        if (bootstrap is not null)
        {
            if (bootstrap.PipeName != pipeName)
                throw new ArgumentException("Bootstrap pipe identity does not match the host.", nameof(bootstrap));
            builder.Services.AddSingleton(bootstrap);
            builder.Services.AddSingleton<KeeperRpcAuthorizationInterceptor>();
        }
        builder.Services.AddGrpc(options =>
        {
            options.EnableDetailedErrors = detailedErrors;
            options.MaxReceiveMessageSize = Contracts.Keeper.V1.KeeperTransportLimits.MessageBytes;
            options.MaxSendMessageSize = Contracts.Keeper.V1.KeeperTransportLimits.MessageBytes;
            if (bootstrap is not null)
                options.Interceptors.Add<KeeperRpcAuthorizationInterceptor>();
        });
        builder.Services.AddSingleton<Generations.ResponseFinalizationTracker>();
        builder.Services.AddSingleton<Requests.KeeperPendingRequestRegistry>();
        builder.Services.AddSingleton<Generations.KeeperEventBus>();
        builder.Services.AddSingleton(sp => new Generations.KeeperLifecycle(
            sp.GetRequiredService<Core.Engine.IRequestQueue>(),
            sp.GetRequiredService<Core.Engine.IExecutionList>(),
            sp.GetRequiredService<Generations.ResponseFinalizationTracker>(),
            new Generations.KeeperDispatchGate(sp.GetRequiredService<Core.Engine.DrainGate>())));
        return builder;
    }

    /// <summary>
    /// Build host HTTP/2 current-user. Caller quyết định services/endpoints để host dùng được
    /// cho production lẫn transport probes, không tạo implicit production singletons.
    /// </summary>
    public static WebApplication Build(string pipeName, Action<IServiceCollection> configureServices,
        Action<WebApplication> configureEndpoints, bool detailedErrors = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        ArgumentNullException.ThrowIfNull(configureServices);
        ArgumentNullException.ThrowIfNull(configureEndpoints);

        var builder = ConfigureBuilder(WebApplication.CreateBuilder(), pipeName, detailedErrors);
        configureServices(builder.Services);
        var app = builder.Build();
        configureEndpoints(app);
        return app;
    }
}
