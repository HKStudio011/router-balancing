#if WINDOWS
using System.Runtime.InteropServices;
#endif
using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RouterBalancing.Core.Capabilities;
using RouterBalancing.Core.Combos;
using RouterBalancing.Core.Dataset;
using RouterBalancing.Core.Engine;
using RouterBalancing.Core.Localization;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Notifications;
using RouterBalancing.Core.Platform;
using RouterBalancing.Core.Providers;
using RouterBalancing.Core.Proxies;
using RouterBalancing.Core.Security;
using RouterBalancing.Core.Server;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Stats;
using RouterBalancing.Core.Storage;
using RouterBalancing.Core.Tools;
using RouterBalancing.Core.Update;
using RouterBalancing.SocketOwner.ControlPlane;
using RouterBalancing.Core.Usage;
#if WINDOWS
using router_balancing.Platforms.Windows;
#endif
using router_balancing.Services;

namespace router_balancing
{
    public static class MauiProgram
    {
        public static MauiApp CreateMauiApp()
        {
            // WebView cache là runtime state; ghi trong payload sẽ làm manifest/hash validation thất bại.
            WebViewRuntimeEnvironment.Configure(StoragePathProvider.GetRuntimeDirectory());
            // Instance thứ 2 thoát luôn — trước khi tạo bất kỳ service nào.
            // Environment.Exit an toàn ở đây vì CreateMauiApp chạy trước khi window được tạo.
            if (!SingleInstanceGuard.TryAcquire())
            {
                Environment.Exit(0);
            }

            // Migration PHẢI chạy trước Build(): App ctor inject IProxyHost →
            // IAppSettingsService đọc bảng AppSettings khi còn chưa được migrate.
            if (!TryInitializeDatabase())
            {
                // Thoát mã lỗi khác 0 — không bao giờ chạy tiếp trên DB chưa migrate.
                Environment.Exit(1);
            }

            var builder = MauiApp.CreateBuilder();
            builder
                .UseMauiApp<App>()
                .ConfigureFonts(fonts =>
                {
                    fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                });

            builder.Services.AddMauiBlazorWebView();

            // DB file trong AppData — không theo thư mục cài app (Program Files ghi chỉ đọc)
            builder.Services.AddDbContextFactory<RouterBalancingDbContext>(options =>
                options.UseSqlite($"Data Source={StoragePathProvider.GetDatabasePath()}"));

            builder.Services.AddSingleton<ISecretProtector, DpapiSecretProtector>();
            builder.Services.AddSingleton<IAppSettingsService, AppSettingsService>();
            builder.Services.AddSingleton<ILogService, LogService>();
            // TraceFeed singleton của app — ProxyHost.StartAsync re-register ĐÚNG instance
            // này vào container proxy, UI và pipeline cùng đọc 1 feed
            builder.Services.AddSingleton<ITraceFeed, TraceFeed>();
            // ApiMonitorStore singleton cùng pattern: ProxyHost.StartAsync re-register cùng
            // instance vào container proxy — panel và hooks ghi/đọc 1 store.
            // Concrete PHẢI đăng ký trước factory: OwnerEventRelay inject ApiMonitorStore và
            // factory resolve concrete — thiếu dòng này làm render Dashboard nổ
            // "No service for type ApiMonitorStore" (regression 67ae729) và readiness ACK
            // không bao giờ được gửi sau Dashboard render.
            builder.Services.AddSingleton<ApiMonitorStore>();
            builder.Services.AddSingleton(sp => (IApiMonitorStore)sp.GetRequiredService<ApiMonitorStore>());
            // DatasetSink singleton: ProxyRequestHandler (proxy container) Capture sau tee 2xx,
            // UI Settings đọc Stats/Changed — cùng pattern IApiMonitorStore; App ctor dispose
            // khi process thoát để flush dòng cuối (spec dataset §7.6).
            builder.Services.AddSingleton<IDatasetSink, DatasetSink>();
            // DrainGate singleton: UpdateCoordinator (UI) BeginDrain/CancelDrain và
            // DispatcherLoop (proxy container) phải cùng 1 gate — ProxyHost.StartAsync
            // re-register instance này vào container proxy
            builder.Services.AddSingleton<DrainGate>();
            // Quota gate singleton cùng pattern DrainGate: DispatcherLoop (proxy container) mở
            // window, còn ProviderService/ProviderAccountService/ProxyService (UI container) xóa
            // window khi user sửa cấu hình — bắt buộc cùng 1 instance, ProxyHost.StartAsync
            // re-register đúng instance này vào container proxy.
            builder.Services.AddSingleton<IProviderQuotaGate, ProviderQuotaGate>();
            // Stats: invalidation + journal writer — writer subscribe ITraceFeed trong ctor,
            // ProxyHost ctor eager-create để singleton gắn feed từ trước request đầu tiên
            builder.Services.AddSingleton<IStatsInvalidationSource, StatsInvalidationSource>();
            builder.Services.AddSingleton<IRequestJournalWriter, RequestJournalWriter>();
            // StatsService stateless, chỉ đọc journal — singleton cho StatsPanel (Task 4/6)
            builder.Services.AddSingleton<IStatsService, StatsService>();
            builder.Services.AddSingleton<LocalizationService>();
            // Scoped: ThemeService phụ thuộc IJSRuntime — lifetime scoped để Blazor resolve được
            // (singleton không được inject scoped service).
            builder.Services.AddScoped<ThemeService>();
            builder.Services.AddScoped<ToastService>();
            // Scoped như ThemeService: ClipboardService phụ thuộc IJSRuntime scoped
            builder.Services.AddScoped<IClipboardService, ClipboardService>();
            // Tray + tự khởi động cùng Windows: bản Windows thật, nền tảng khác là no-op
#if WINDOWS
            builder.Services.AddSingleton<ITrayService, TrayService>();
            builder.Services.AddSingleton<IStartupRegistration, StartupRegistration>();
#else
            builder.Services.AddSingleton<ITrayService, NullTrayService>();
            builder.Services.AddSingleton<IStartupRegistration, NullStartupRegistration>();
#endif
            // WindowState là nguồn cờ cho ErrorNotifier chọn kênh toast/notification (spec §2.3) —
            // App.xaml.cs đặt cờ; Core chỉ thấy qua IDesktopState
            builder.Services.AddSingleton<WindowState>();
            builder.Services.AddSingleton<IDesktopState>(sp => sp.GetRequiredService<WindowState>());
            // Gom cụm lỗi 30s + kênh thông báo (spec error-notify-client-name §2.2/§2.3).
            // Factory TƯỜNG MINH vì translator là Func<string,string> — DI mặc định không resolve
            // được delegate. LocalizationService là singleton nên bắt một lần trong closure là
            // an toàn; indexer của nó tự đọc language hiện hành nên đổi language có hiệu lực ngay.
            builder.Services.AddSingleton<ErrorAlertAggregator>(sp =>
            {
                var localization = sp.GetRequiredService<LocalizationService>();
                return new ErrorAlertAggregator(
                    sp.GetRequiredService<ILogService>(),
                    sp.GetRequiredService<IRequestJournalWriter>(),
                    sp.GetRequiredService<TimeProvider>(),
                    key => localization[key]);
            });
            // Singleton chỉ phụ thuộc singleton (aggregator/deskstate/tray/settings/log) — không
            // captive dependency; ToastService scoped đi qua event InAppAlertRequested (spec §2.3)
            builder.Services.AddSingleton<ErrorNotifier>();
            // NavigationManager scoped theo circuit nên singleton không inject được nó — capture
            // từ MainLayout (spec §2.4)
            builder.Services.AddSingleton<AppNavigation>();
            // Outbound proxy pool (spec proxy-pool §4)
            builder.Services.AddSingleton(TimeProvider.System);           // ProxyPool tính cooldown down theo system clock
            // Múi giờ máy cho UI: StatsService (cửa sổ "Hôm nay" + bucket) và ApiMonitorStore
            // ("Token hôm nay") resolve qua ctor tham số zone — TimeProvider.System luôn trả
            // offset 0 nên không suy ra giờ máy từ đồng hồ được.
            // UsageDailyService KHÔNG dùng múi này: ledger vẫn khóa theo NGÀY UTC (spec §2.7.2)
            // — đổi sang múi máy phải migrate lại khóa UsageDaily, không làm trong bug fix này.
            builder.Services.AddSingleton(TimeZoneInfo.Local);
            builder.Services.AddSingleton<IProxyPool, ProxyPool>();       // singleton: giữ down-state + RR cursor
            builder.Services.AddSingleton<IProxyEchoClient, ProxyEchoClient>();
            builder.Services.AddTransient<ProxyHealthHandler>();          // transient per HttpClient pipeline
            builder.Services.AddTransient<ProviderProbeTimeoutHandler>();  // probe timeout per request (settings.providerProbeTimeoutSec)
            // Resolver singleton: dispatch theo provider+account (most-specific-wins, D1)
            builder.Services.AddSingleton<IProxySelectionResolver, ProxySelectionResolver>();
            // T9 (UI) inject IProxyService — đăng ký tại đây để DI tự resolve ctor 4 tham số
            builder.Services.AddSingleton<IProxyService, ProxyService>();
            builder.Services.AddSingleton<IOwnerControlClient, OwnerControlClientFactory>();
            builder.Services.AddSingleton<OwnerConfigurationInvalidator>();
            builder.Services.AddSingleton<OwnerEventRelay>();
            builder.Services.AddSingleton<IConfigurationChangeNotifier>(sp =>
                sp.GetRequiredService<OwnerConfigurationInvalidator>());
            builder.Services.AddSingleton<IProxyHost, SocketOwnerProxyHost>();
            // provider-probe + free-model-sync: 2 outbound point dùng proxy (spec §6) —
            // AddHttpClient(name) lần 2 trả về builder cùng registry: config dồn vào
            // client timeout sẵn có, không tạo client thứ 3
            builder.Services.AddHttpClient(ProviderRequestFactory.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    Proxy = new RoundRobinWebProxy(),
                    UseProxy = true,
                    ConnectTimeout = TimeSpan.FromSeconds(60),
                })
                .AddHttpMessageHandler<ProxyHealthHandler>();
            builder.Services.AddHttpClient(FreeModelSyncService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    Proxy = new RoundRobinWebProxy(),
                    UseProxy = true,
                    ConnectTimeout = TimeSpan.FromSeconds(60),
                })
                .AddHttpMessageHandler<ProxyHealthHandler>();
            // Named client cho test connection/fetch models/metadata — timeout per-request
            // qua ProviderProbeTimeoutHandler (spec manual-retry §3.8): đổi setting có hiệu lực ngay
            builder.Services.AddHttpClient(ProviderRequestFactory.HttpClientName,
                client => client.Timeout = Timeout.InfiniteTimeSpan)
                .AddHttpMessageHandler<ProviderProbeTimeoutHandler>();
            builder.Services.AddSingleton<IProviderService, ProviderService>();
            builder.Services.AddSingleton<IModelService, ModelService>();
            builder.Services.AddSingleton<IFreeModelSyncService, FreeModelSyncService>();
            builder.Services.AddSingleton<IOpenCodeConfigService, OpenCodeConfigService>();
            builder.Services.AddSingleton<IOpenCodeConfigFileWriter, OpenCodeConfigFileWriter>();
            // Sync list model free lớn hơn probe 10s — timeout 30s (spec provider-free §6.1)
            builder.Services.AddHttpClient(FreeModelSyncService.HttpClientName,
                client => client.Timeout = TimeSpan.FromSeconds(30));
            // Sổ usage ngày dùng chung cho UI + proxy; TimeProvider.System đã đăng ký phía trên.
            builder.Services.AddSingleton<IUsageDailyService, UsageDailyService>();
            builder.Services.AddSingleton<IProviderAccountService, ProviderAccountService>();
            builder.Services.AddSingleton<IComboService, ComboService>();
            builder.Services.AddSingleton<IComboCapabilityCalculator, ComboCapabilityCalculator>();
            // Singleton chia sẻ với proxy container qua ProxyHost (spec §4.1) — event KeysChanged
            // của CHÍNH instance này làm auth cache của proxy invalidate khi UI CRUD key.
            builder.Services.AddSingleton<IClientKeyService, ClientKeyService>();
            builder.Services.AddSingleton<IModelMetadataService, ModelMetadataService>();
            // Thứ tự đăng ký = thứ tự chain: nguồn giàu nhất trước — Ollama tags (full-list
            // 3 dimension) → NVIDIA catalog (modality + context từ trang chính thức) → endpoint
            // probe (positive-only).
            builder.Services.AddSingleton<IModelMetadataProvider, OllamaTagsMetadataProvider>();
            builder.Services.AddSingleton<IModelMetadataProvider, NvidiaCatalogMetadataProvider>();
            builder.Services.AddSingleton<IModelMetadataProvider, ProviderEndpointMetadataProvider>();
            // Capability writer singleton (spec capability-model §5): importer catalog/probe và
            // UI chỉ ghi fact capability qua IModelCapabilityWriter — không tự đụng entity.
            builder.Services.AddSingleton<IModelCapabilityWriter, ModelCapabilityWriter>();
            // Capability reader singleton (spec capability-model §7): generator config, combo
            // calculator, badge UI và /v1/models đọc fact capability qua đúng một accessor.
            builder.Services.AddSingleton<IModelCapabilityReader, ModelCapabilityReader>();
            builder.Services.AddSingleton<LogRetentionWorker>();
            builder.Services.AddSingleton<FreeModelSyncWorker>();

            // Application update (spec §6–§9): DrainGate đã đăng ký trên — UpdateCoordinator
            // phải dùng chung instance gate đó; UpdateCheckService do App ctor gọi Start()
            builder.Services.AddSingleton<IAppUpdateService>(_ => new GitHubAppUpdateService(new HttpClient()));
            builder.Services.AddSingleton<IAppShutdown, MauiAppShutdown>();
            builder.Services.AddSingleton<IGenerationalUpdateLauncher, GenerationalUpdateLauncher>();
            builder.Services.AddSingleton<UpdateCoordinator>(sp => new UpdateCoordinator(
                sp.GetRequiredService<IAppUpdateService>(),
                sp.GetRequiredService<DrainGate>(),
                sp.GetRequiredService<IProxyHost>(),
                sp.GetRequiredService<IAppShutdown>(),
                sp.GetRequiredService<ILogService>(),
                StoragePathProvider.GetQueueSnapshotPath(),
                sp.GetRequiredService<IGenerationalUpdateLauncher>()));
            builder.Services.AddSingleton<UpdateCheckService>();

#if DEBUG
            builder.Services.AddBlazorWebViewDeveloperTools();
            builder.Logging.AddDebug();
#endif

            return builder.Build();
        }

        /// <summary>
        /// Chạy auto-migration. Nếu thất bại: ghi fallback độc lập DB (file thường), hiện dialog
        /// nếu cơ chế dialog khả dụng ở ngữ cảnh này, giải mutex single-instance và trả <see langword="false"/>
        /// để caller thoát mã lỗi — không cho app chạy tiếp với DB chưa migrate.
        /// </summary>
        private static bool TryInitializeDatabase()
        {
            try
            {
                // Protector cho legacy apiKey migration: settings key cũ phải giải mã được
                // trước khi UI gỡ settings apiKey (spec client-keys §3).
                DbInitializer.Initialize(new DpapiSecretProtector());
                return true;
            }
            catch (Exception ex)
            {
                // KHÔNG dùng ILogService/ILogger tại đây: mọi logger đều ghi vào chính SQLite DB
                // vừa migrate thất bại → circular failure (log sẽ hỏng theo hoặc mất trắng).
                // Fallback phải độc lập DB: startup-error.log dưới app data + dialog nếu chạy được.
                var errorLogPath = StartupErrorReporter.Report(ex, StartupErrorReporter.DefaultLogPath);
                ShowStartupErrorDialog(ex, errorLogPath);
                SingleInstanceGuard.Release();
                return false;
            }
        }

        /// <summary>
        /// Hiện lỗi khởi động cho người dùng. Chỉ có MessageBox (Win32) ở Windows —
        /// MAUI app không tham chiếu WindowsDesktop nên WinForms MessageBox không dùng được,
        /// và CreateMauiApp chạy trước khi window/platform lifecycle tồn tại.
        /// </summary>
        private static void ShowStartupErrorDialog(Exception exception, string? errorLogPath)
        {
#if WINDOWS
            var details = errorLogPath is null
                ? "The error log file could not be written either."
                : $"Details were written to:{Environment.NewLine}{errorLogPath}";
            MessageBoxW(
                IntPtr.Zero,
                $"router-balancing cannot start: database migration failed.{Environment.NewLine}{Environment.NewLine}" +
                $"{exception.GetType().FullName}: {exception.Message}{Environment.NewLine}{Environment.NewLine}" +
                $"{details}{Environment.NewLine}{Environment.NewLine}" +
                "The application will now close.",
                "router-balancing",
                uType: 0x00000010 | 0x00010000 /* MB_ICONERROR | MB_SETFOREGROUND */);
#else
            // Không có cơ chế dialog nào gọi được trên Android/iOS/MacCatalyst ở điểm này
            // (chưa có Activity/Window): startup-error.log + exit code != 0 là fallback duy nhất.
#endif
        }

#if WINDOWS
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int MessageBoxW(IntPtr hWnd, string lpText, string lpCaption, uint uType);
#endif
    }
}
