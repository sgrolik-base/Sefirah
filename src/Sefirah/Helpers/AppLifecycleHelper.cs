using Sefirah.Data.AppDatabase;
using Sefirah.Data.AppDatabase.Repository;
using Sefirah.Models;
#if WINDOWS
using Sefirah.Platforms.Windows;
#else
using Sefirah.Platforms.Desktop;
#endif
using Sefirah.Services;
using Sefirah.Services.Integrations;
using Sefirah.Services.Integrations.HubSpot;
using Sefirah.Services.Transfer;
using Sefirah.Services.Integrations.GoogleContacts;
using Sefirah.Services.Settings;
using Sefirah.Services.Socket;
using Sefirah.Utils;
using Sefirah.ViewModels;
using Sefirah.ViewModels.Settings;
using Serilog;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace Sefirah.Helpers;

/// <summary>
/// Provides static helper to manage app lifecycle.
/// </summary>
public static class AppLifecycleHelper
{
    /// <summary>
    /// Gets application package version.
    /// </summary>
    public static Version AppVersion { get; } =
        new(Package.Current.Id.Version.Major, Package.Current.Id.Version.Minor, Package.Current.Id.Version.Build, Package.Current.Id.Version.Revision);

    public static async Task InitializeAppComponentsAsync()
    {
        var discoveryService = Ioc.Default.GetRequiredService<IDiscoveryService>();
        var networkService = Ioc.Default.GetRequiredService<INetworkService>();
        var deviceManager = Ioc.Default.GetRequiredService<IDeviceManager>();
        var adbService = Ioc.Default.GetRequiredService<IAdbService>();
        var updateService = Ioc.Default.GetRequiredService<IUpdateService>();
        var phoneLineService = Ioc.Default.GetRequiredService<IPhoneLineService>();
#if WINDOWS
        var notificationHandler = Ioc.Default.GetRequiredService<IPlatformNotificationHandler>();
        await notificationHandler.RegisterForNotifications();
#endif

        await deviceManager.Initialize();

        await Task.WhenAll(Ioc.Default.GetServices<IFeature>().Select(feature => feature.InitializeAsync()));

        await networkService.StartServerAsync();
        await discoveryService.StartDiscoveryAsync();

        _ = Task.WhenAll(
            adbService.StartAsync(),
            updateService.CheckForUpdatesAsync(),
            phoneLineService.InitializeAsync(),
            Task.Run(LocalAppPaths.PruneTemporaryFolder)
        );
    }

    public static IApplicationBuilder ConfigureApp(this App app, LaunchActivatedEventArgs args)
    {
        return app.CreateBuilder(args)
            .Configure(host => host
#if DEBUG
                // Switch to Development environment when running in DEBUG
                .UseEnvironment(Environments.Development)
#endif
                .UseLogging(configure: (context, logBuilder) =>
                {
                    // Configure log levels for different categories of logging
                    logBuilder
                        .SetMinimumLevel(
                            context.HostingEnvironment.IsDevelopment() ?
                                LogLevel.Debug :
                                LogLevel.Warning)

                        // Default filters for core Uno Platform namespaces
                        .CoreLogLevel(LogLevel.Error);

                }, enableUnoLogging: false)
                .UseSerilog(
                    consoleLoggingEnabled: true,
                    fileLoggingEnabled: true,
                    configureLogger: config =>
                    {
                        config.WriteTo.File(
                            Path.Combine(ApplicationData.Current.LocalFolder.Path, "Logs", "Log_.log"),
                            rollingInterval: RollingInterval.Day,
                            retainedFileCountLimit: 7
                        );
                    }
                )
                .UseConfiguration(configure: configBuilder =>
                    configBuilder
                        .EmbeddedSource<App>()
                        .Section<AppConfig>()
                )
                .UseLocalization()
                .ConfigureServices((context, services) => services

                .AddSingleton<ILogger>(sp => sp.GetRequiredService<ILogger<App>>())

                // Settings Services
                .AddSingleton<IUserSettingsService, UserSettingsService>()
                .AddSingleton<IGeneralSettingsService, GeneralSettingsService>(sp => new GeneralSettingsService(((UserSettingsService)sp.GetRequiredService<IUserSettingsService>()).GetSharingContext()))
                .AddSingleton<IAppThemeModeService, AppThemeModeService>()

                // Database and Repositories
                .AddSingleton<DatabaseContext>()
                .AddSingleton<DeviceRepository>()
                .AddSingleton<RemoteAppRepository>()
                .AddSingleton<ContactRepository>()
                .AddSingleton<SmsRepository>()
                .AddSingleton<CallLogRepository>()
                .AddSingleton<NotificationRepository>()

                // Platform-specific services
                .AddPlatformServices()
                // Services
                .AddSingleton<IDeviceManager, DeviceManager>()
                .AddSingleton(sp => (ITcpServerProvider)sp.GetRequiredService<INetworkService>())
                .AddSingleton(sp => (ISessionManager)sp.GetRequiredService<INetworkService>())
                .AddSingleton<IMdnsService, MdnsService>()
                .AddSingleton<IDiscoveryService, DiscoveryService>()
                .AddSingleton<INetworkService, NetworkService>()

                .AddFeature<INotificationFeature, NotificationFeature>()
                .AddFeature<IBatteryAlertFeature, BatteryAlertFeature>()
                .AddFeature<IClipboardFeature, ClipboardFeature>()
                .AddFeature<IRemoteMediaFeature, RemoteMediaFeature>()
                .AddFeature<IPlaySoundFeature, PlaySoundFeature>()
                .AddFeature<IActionFeature, ActionFeature>()
                .AddSingleton<IFileTransferService, FileTransferService>()
                .AddSingleton<CallEventPublisher>()
                .AddSingleton<SalesTabSwitcher>()
                .AddFeature<ISmsFeature, SmsFeature>()
                .AddFeature<ICallFeature, CallFeature>()

                .AddSingleton<IMessageHandler, MessageHandler>()
                .AddSingleton<Lazy<IMessageHandler>>(sp => new Lazy<IMessageHandler>(() => sp.GetRequiredService<IMessageHandler>()))
                .AddSingleton<IAdbService, AdbService>()
                .AddSingleton<IScreenMirrorService, ScreenMirrorService>()
                .AddSingleton(_ => new ContactContextStore(TimeProvider.System))
                .AddGoogleContacts()
                // Call-event outbox (F09). No sink is registered: nothing is sent anywhere until an integration is configured.
                .AddSingleton(sp =>
                {
                    var outbox = new CallOutbox(Path.Combine(ApplicationData.Current.LocalFolder.Path, "Integrations", "call-outbox.json"));
                    // Path and exception type only, never file content (it holds phone numbers).
                    if (outbox.CorruptBackupPath is not null)
                        sp.GetRequiredService<ILogger>().LogWarning("Call outbox file was unreadable; kept a copy at {Path}. New call events will be reconciled before any send.", outbox.CorruptBackupPath);
                    if (outbox.LoadError is not null)
                        sp.GetRequiredService<ILogger>().LogWarning("Call outbox file could not be opened ({Error}); it is left untouched and the load is retried before each use.", outbox.LoadError);
                    return outbox;
                })
                // Confirmed CRM write of call outcomes (F10). Off until the user saves a HubSpot token (IHubSpotCredentialStore is
                // empty by default); nothing is queued or sent without an explicit confirmation in the call write dialog.
                .AddSingleton<IHubSpotHttp, HttpClientHubSpotHttp>()
                .AddSingleton(sp => new CallWriteStore(Path.Combine(ApplicationData.Current.LocalFolder.Path, "Integrations", "call-writes.json")))
                .AddSingleton(sp => new HubSpotCallSink(sp.GetRequiredService<IHubSpotHttp>(), sp.GetRequiredService<IHubSpotCredentialStore>(), sp.GetRequiredService<CallWriteStore>()))
                .AddSingleton(sp => new HubSpotContactLookup(sp.GetRequiredService<IHubSpotHttp>(), sp.GetRequiredService<IHubSpotCredentialStore>()))
                .AddSingleton(sp => new CallWriteService(sp.GetRequiredService<CallOutbox>(), sp.GetRequiredService<CallWriteStore>(), sp.GetRequiredService<HubSpotCallSink>()))
                // Compass write-back via MCP log_client_contact. Off by default (CompassWriteBackEnabled); nothing is searched or sent
                // until the user turns it on, signs in and confirms a draft. Own outbox file: one call may also go to HubSpot.
                .AddSingleton<Sefirah.Services.Integrations.Compass.ICompassSettings>(sp => (GeneralSettingsService)sp.GetRequiredService<IGeneralSettingsService>())
                .AddSingleton<Sefirah.Services.Integrations.Compass.ICompassHttp, Sefirah.Services.Integrations.Compass.HttpClientCompassHttp>()
                .AddSingleton(sp => new Sefirah.Services.Integrations.Compass.CompassOAuthClient(
                    sp.GetRequiredService<Sefirah.Services.Integrations.GoogleContacts.ISecretStore>(), sp.GetRequiredService<Sefirah.Services.Integrations.Compass.ICompassHttp>(),
                    TimeProvider.System, sp.GetRequiredService<Sefirah.Services.Integrations.GoogleContacts.IAuthorizationCodeReceiver>(),
                    sp.GetRequiredService<Sefirah.Services.Integrations.GoogleContacts.IBrowserLauncher>()))
                .AddSingleton(sp => new Sefirah.Services.Integrations.Compass.CompassMcpClient(
                    sp.GetRequiredService<Sefirah.Services.Integrations.Compass.ICompassHttp>(), sp.GetRequiredService<Sefirah.Services.Integrations.Compass.CompassOAuthClient>()))
                .AddSingleton(sp => new Sefirah.Services.Integrations.Compass.CompassWriteStore(Path.Combine(ApplicationData.Current.LocalFolder.Path, "Integrations", "compass-writes.json")))
                .AddSingleton(sp => new Sefirah.Services.Integrations.Compass.CompassCallSink(
                    sp.GetRequiredService<Sefirah.Services.Integrations.Compass.CompassMcpClient>(), sp.GetRequiredService<Sefirah.Services.Integrations.Compass.CompassOAuthClient>(),
                    sp.GetRequiredService<Sefirah.Services.Integrations.Compass.ICompassSettings>(), sp.GetRequiredService<Sefirah.Services.Integrations.Compass.CompassWriteStore>()))
                .AddSingleton(sp => new Sefirah.Services.Integrations.Compass.CompassCallService(
                    new CallOutbox(Path.Combine(ApplicationData.Current.LocalFolder.Path, "Integrations", "compass-outbox.json")),
                    sp.GetRequiredService<Sefirah.Services.Integrations.Compass.CompassWriteStore>(), sp.GetRequiredService<Sefirah.Services.Integrations.Compass.CompassCallSink>(),
                    sp.GetRequiredService<Sefirah.Services.Integrations.Compass.CompassMcpClient>(), sp.GetRequiredService<Sefirah.Services.Integrations.Compass.ICompassSettings>()))

                // ViewModels
                .AddSingleton<MainPageViewModel>()
                .AddSingleton<DevicesViewModel>()
                .AddSingleton<AppsViewModel>()
                .AddSingleton<MessagesViewModel>()
                .AddSingleton<CallsPageViewModel>()
                )
            );
    }

    /// <summary>
    /// Shows exception on the Debug Output.
    /// </summary>
    public static void HandleAppUnhandledException(Exception? ex)
    {
        Ioc.Default.GetService<ILogger>()?.LogCritical("Unhandled exception {ex}", ex);
    }

    public static async Task HandleStartupTaskAsync(bool enable)
    {
#if WINDOWS
        var startupTask = await StartupTask.GetAsync("8B5D3E3F-9B69-4E8A-A9F7-BFCA793B9AF0");

        if (enable)
        {
            if (startupTask.State is StartupTaskState.Disabled)
                await startupTask.RequestEnableAsync();
        }
        else
        {
            if (startupTask.State is StartupTaskState.Enabled)
                startupTask.Disable();
        }
#endif
    }
}
