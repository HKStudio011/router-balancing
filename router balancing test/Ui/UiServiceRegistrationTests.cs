namespace router_balancing_test.Ui;

/// <summary>
/// Contract DI của UI container: Dashboard render ApiMonitorPanel/RequestDetailModal
/// (inject IApiMonitorStore) và App ctor resolve OwnerEventRelay (inject ApiMonitorStore
/// concrete). Thiếu đăng ký concrete làm render Dashboard nổ
/// "No service for type 'ApiMonitorStore'" → readiness ACK không bao giờ được gửi →
/// fresh install/update luôn RecoveryRequired (regression 67ae729).
/// </summary>
public sealed class UiServiceRegistrationTests
{
    [Fact]
    public void MauiProgram_RegistersApiMonitorStoreConcrete_BeforeInterfaceFactory()
    {
        var source = File.ReadAllText(Path.Combine(FindRepoRoot(), "router-balancing", "MauiProgram.cs"));

        var concrete = source.IndexOf("AddSingleton<ApiMonitorStore>", StringComparison.Ordinal);
        var factory = source.IndexOf("(IApiMonitorStore)sp.GetRequiredService<ApiMonitorStore>", StringComparison.Ordinal);

        Assert.True(concrete >= 0,
            "MauiProgram must register ApiMonitorStore concrete in the UI container.");
        Assert.True(factory >= 0,
            "MauiProgram must expose IApiMonitorStore from the same concrete instance.");
        Assert.True(concrete < factory,
            "Concrete ApiMonitorStore registration must precede the IApiMonitorStore factory.");
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null
               && !File.Exists(Path.Combine(directory.FullName, "router-balancing.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("Cannot locate router-balancing.slnx.");
    }
}
