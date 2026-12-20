namespace BusLane;

using System.Text.Json;
using Avalonia;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Models.Logging;
using Serilog;
using Serilog.Events;

using Services.Abstractions;
using Services.Auth;
using Services.Infrastructure;
using Services.Mcp;
using Services.Monitoring;
using Services.ServiceBus;
using Services.Storage;
using Services.Dashboard;
using Services.Diagnostics;
using Services.Terminal;
using Services.Update;
using Services.Security;
using ViewModels;
using Velopack;

class Program
{
    public static IServiceProvider? Services { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build().Run();

        // Build configuration from appsettings files
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .Build();

        // Check if telemetry is enabled in user preferences
        var telemetryEnabled = IsTelemetryEnabled();

        // Get Sentry DSN from configuration or environment variable
        var sentryDsn = telemetryEnabled
            ? configuration["Sentry:Dsn"]
              ?? Environment.GetEnvironmentVariable("SENTRY_DSN")
              ?? ""
            : "";

        // Initialize Sentry SDK only if telemetry is enabled
        using var sentryDisposable = SentrySdk.Init(o =>
        {
            o.Dsn = sentryDsn;
            o.Debug = false;
            o.TracesSampleRate = 1.0;
            o.IsGlobalModeEnabled = true;
            o.AutoSessionTracking = true;
            o.AttachStacktrace = true;
        });

        // Configure Serilog with Sentry sink
        ConfigureLogging(sentryDsn);
        
        try
        {
            Log.Information("Starting BusLane application");
            
            var services = new ServiceCollection();
            ConfigureServices(services);
            Services = services.BuildServiceProvider();

            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Application terminated unexpectedly");
            SentrySdk.CaptureException(ex);
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    private static void ConfigureLogging(string sentryDsn = "")
    {
        var logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BusLane",
            "logs",
            "buslane-.log");

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Information)
            .MinimumLevel.Override("System", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.Console(
                outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .WriteTo.File(
                logPath,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
            .WriteTo.Sentry(o =>
            {
                o.Dsn = sentryDsn;
                o.MinimumBreadcrumbLevel = LogEventLevel.Debug;
                o.MinimumEventLevel = LogEventLevel.Error;
                o.AttachStacktrace = true;
                o.SendDefaultPii = false;
            })
            .CreateLogger();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        // Infrastructure services
        services.AddSingleton<IVersionService, VersionService>();
        services.AddSingleton<ISecretRedactor, SecretRedactor>();
        services.AddSingleton<IEncryptionService, EncryptionService>();
        services.AddSingleton<IPreferencesService, PreferencesService>();
        services.AddSingleton<IMcpAuditLogService, McpAuditLogService>();
        services.AddSingleton<IMcpDesktopBridgeService, McpDesktopBridgeService>();
        services.AddSingleton<IKeyboardShortcutService, KeyboardShortcutService>();
        services.AddSingleton<IAppLockService, AppLockService>();
        RegisterBiometricAuthService(services);
        services.AddSingleton<ILogSink, LogSink>();
        
        // Auth services
        services.AddSingleton<IAzureAuthService, AzureAuthService>();
        
        // Service Bus services - unified operations
        services.AddSingleton<IServiceBusOperationsFactory>(sp =>
        {
            var auth = sp.GetRequiredService<IAzureAuthService>();
            return new ServiceBusOperationsFactory(() => auth.ArmClient);
        });
        services.AddSingleton<INamespaceTopologyService, NamespaceTopologyService>();
        services.AddSingleton<IScheduledMessageStore>(sp => new ScheduledMessageStore(
            sp.GetRequiredService<IEncryptionService>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ICorrelationMessageCatalog, CorrelationMessageCatalog>();
        services.AddSingleton<ICorrelationRefreshDelay, CorrelationRefreshDelay>();
        services.AddSingleton<ICorrelationMessageComparisonService, CorrelationMessageComparisonService>();
        services.AddSingleton<IReplayAuditStore, ReplayAuditStore>();
        services.AddSingleton<IReplayDelay, ReplayDelay>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IMessageReplayService, MessageReplayService>();
        services.AddSingleton<IAzureResourceService, AzureResourceService>();
        services.AddSingleton<IConnectionStorageService, ConnectionStorageService>();
        services.AddSingleton<IScheduledMessageManagementService, ScheduledMessageManagementService>();
        services.AddSingleton<IConnectionBackupService, ConnectionBackupService>();

        // Monitoring services for Live Stream, Charts, and Alerts
        services.AddSingleton<ILiveStreamService, LiveStreamService>();
        services.AddSingleton<INamespaceInboxScoringService, NamespaceInboxScoringService>();
        services.AddSingleton<INamespaceInboxReviewStore, NamespaceInboxReviewStore>();
        services.AddSingleton<INotificationChannel, WebhookNotificationChannel>();
        services.AddSingleton<IAlertService>(sp => new AlertService(
            notificationChannels: sp.GetServices<INotificationChannel>()));
        services.AddSingleton<INotificationService, NotificationService>();
        services.AddSingleton<ITerminalSessionService, TerminalSessionService>();
        services.AddSingleton<IDiagnosticBundleService, DiagnosticBundleService>();

        // Update services
        services.AddSingleton<IVelopackUpdateManager, VelopackUpdateManager>();
        services.AddSingleton<IUpdateService, UpdateService>();
        services.AddSingleton<IWhatsNewService, WhatsNewService>();

        // Add dashboard services
        services.AddSingleton<IDashboardRefreshService, DashboardRefreshService>();
        services.AddTransient<ViewModels.Dashboard.NamespaceInboxViewModel>();
        services.AddTransient<ViewModels.Dashboard.NamespaceDashboardViewModel>();

        // Main ViewModel with unified services
        services.AddSingleton<MainWindowViewModel>(sp => new MainWindowViewModel(
            sp.GetRequiredService<IAzureAuthService>(),
            sp.GetRequiredService<IAzureResourceService>(),
            sp.GetRequiredService<IServiceBusOperationsFactory>(),
            sp.GetRequiredService<IConnectionStorageService>(),
            sp.GetRequiredService<IConnectionBackupService>(),
            sp.GetRequiredService<IVersionService>(),
            sp.GetRequiredService<IPreferencesService>(),
            sp.GetRequiredService<ILiveStreamService>(),
            sp.GetRequiredService<IAlertService>(),
            sp.GetRequiredService<INotificationService>(),
            sp.GetRequiredService<IKeyboardShortcutService>(),
            sp.GetRequiredService<IUpdateService>(),
            sp.GetRequiredService<IDiagnosticBundleService>(),
            sp.GetRequiredService<ITerminalSessionService>(),
            sp.GetRequiredService<IAppLockService>(),
            sp.GetRequiredService<IBiometricAuthService>(),
            sp.GetRequiredService<ILogSink>(),
            sp.GetRequiredService<ViewModels.Dashboard.NamespaceDashboardViewModel>(),
            sp.GetRequiredService<IScheduledMessageStore>(),
            sp.GetRequiredService<INamespaceTopologyService>(),
            correlationMessageCatalog: sp.GetRequiredService<ICorrelationMessageCatalog>(),
            replayAuditStore: sp.GetRequiredService<IReplayAuditStore>(),
            messageReplayService: sp.GetRequiredService<IMessageReplayService>(),
            correlationRefreshDelay: sp.GetRequiredService<ICorrelationRefreshDelay>(),
            correlationComparisonService: sp.GetRequiredService<ICorrelationMessageComparisonService>(),
            scheduledMessageManagementService: sp.GetRequiredService<IScheduledMessageManagementService>(),
            whatsNewService: sp.GetRequiredService<IWhatsNewService>(),
            mcpDesktopBridgeService: sp.GetRequiredService<IMcpDesktopBridgeService>(),
            mcpAuditLogService: sp.GetRequiredService<IMcpAuditLogService>()
        ));

    }

    private static void RegisterBiometricAuthService(IServiceCollection services)
    {
        if (OperatingSystem.IsMacOS())
        {
            services.AddSingleton<IBiometricAuthService, MacOsBiometricAuthService>();
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IBiometricAuthService, WindowsHelloBiometricAuthService>();
            return;
        }

        services.AddSingleton<IBiometricAuthService, NoOpBiometricAuthService>();
    }

    /// <summary>
    /// Reads the telemetry preference directly from the preferences file.
    /// This runs before DI is available, so we read the JSON file manually.
    /// </summary>
    internal static bool IsTelemetryEnabled(string? prefsPath = null)
    {
        try
        {
            prefsPath ??= AppPaths.Preferences;

            if (!File.Exists(prefsPath))
                return false; // Default: disabled (opt-in)

            var json = File.ReadAllText(prefsPath);
            using var doc = JsonDocument.Parse(json);

            if (doc.RootElement.TryGetProperty("enableTelemetry", out var prop))
                return prop.GetBoolean();
        }
        catch
        {
            // If anything fails, default to disabled (opt-in)
        }

        return false;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            // Warning level floods the trace with benign "Value is null" binding notices (null intermediate
            // in a path, e.g. no selected message). Compiled bindings already catch real path errors at build time.
            .LogToTrace(Avalonia.Logging.LogEventLevel.Error);
}
