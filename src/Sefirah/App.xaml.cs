using CommunityToolkit.WinUI;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Windows.AppLifecycle;
using Sefirah.Helpers;
using Sefirah.Services;
using Sefirah.Utils;
using Sefirah.ViewModels;
using Sefirah.Views;
using Sefirah.Views.Onboarding;
using Windows.ApplicationModel.Activation;
using LaunchActivatedEventArgs = Microsoft.UI.Xaml.LaunchActivatedEventArgs;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using WinRT.Interop;
using Sefirah.Data.Models;
using Sefirah.Views.WindowViews;


#if WINDOWS
using Sefirah.Platforms.Windows.Helpers;
using Sefirah.Platforms.Windows.Interop;
#endif

namespace Sefirah;
public partial class App : Application
{
    public static bool HandleClosedEvents { get; set; } = true;
    public static nint WindowHandle { get; private set; }
    public static Window MainWindow { get; private set; } = null!;
    protected IHost? Host { get; private set; }
    
    // Track open DeviceSettingsWindow instances
    private static readonly Dictionary<string, DeviceSettingsWindow> DeviceSettingsWindows = [];

    public App()
    {
        InitializeComponent();
        // Configure exception handlers
        UnhandledException += (sender, e) => AppLifecycleHelper.HandleAppUnhandledException(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (sender, e) => AppLifecycleHelper.HandleAppUnhandledException(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (sender, e) => AppLifecycleHelper.HandleAppUnhandledException(e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _ = ActivateAsync();

        async Task ActivateAsync()
        {
            var builder = this.ConfigureApp(args);
            MainWindow = builder.Window;
            MainWindow.AppWindow.Title = "Sefirah";
            MainWindow.SetWindowIcon();
            if (MainWindow.AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.PreferredMinimumWidth = 360;
                presenter.PreferredMinimumHeight = 400;
            }
#if WINDOWS
            WindowHandle = WindowNative.GetWindowHandle(MainWindow);
            MainWindow.ExtendsContentIntoTitleBar = true;
#endif
#if DEBUG
            MainWindow.UseStudio();
#endif
            Host = builder.Build();
            Ioc.Default.ConfigureServices(Host.Services);
            await Host.StartAsync();

            bool isStartupTask = false;
#if WINDOWS
            var appActivationArguments = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
            isStartupTask = appActivationArguments.Data is IStartupTaskActivatedEventArgs;

            bool isStartupRegistered = ApplicationData.Current.LocalSettings.Values["isStartupRegistered"] is null;
            if (isStartupRegistered)
            {
                await AppLifecycleHelper.HandleStartupTaskAsync(true);
                ApplicationData.Current.LocalSettings.Values["isStartupRegistered"] = true;
            }

            if (appActivationArguments.Data is ProtocolActivatedEventArgs protocolArgs)
                HandleProtocolActivationArgs(protocolArgs);
#endif
            HookEventsForWindow();
            _ = Ioc.Default.GetRequiredService<ISystemTrayService>();

            var rootFrame = EnsureWindowIsInitialized();
            if (rootFrame is null)
                return;

            Ioc.Default.GetRequiredService<IAppThemeModeService>().ManageAppearance(MainWindow);

            if (isStartupTask)
            {
                var userSettingsService = Ioc.Default.GetRequiredService<IUserSettingsService>();
                var startupOption = userSettingsService.GeneralSettingsService.StartupOption;
                switch (startupOption)
                {
                    case StartupOptions.InTray:
                        // Don't activate or show the window
                        break;
                    case StartupOptions.Minimized:
                        // Need to show the window first, then minimize it
                        MainWindow.Activate();
                        await Task.Delay(200);
                        OverlappedPresenter overlappedPresenter = (MainWindow.AppWindow.Presenter as OverlappedPresenter) ?? OverlappedPresenter.Create();
                        if (overlappedPresenter.IsMinimizable)
                        {
                            overlappedPresenter.Minimize();
                        }
                        break;
                    default:
                        MainWindow.Activate();
                        MainWindow.AppWindow.Show();
                        break;
                };
            }
            else
            {
                MainWindow.Activate();
                // Wait for the Window to initialize
                await Task.Delay(10);
                MainWindow.AppWindow.Show();
            }

            rootFrame.Navigate(typeof(Views.SplashScreen));

            await Task.WhenAll(
                AppLifecycleHelper.InitializeAppComponentsAsync(),
                Task.Delay(500));

            bool isOnboarding = ApplicationData.Current.LocalSettings.Values["HasCompletedOnboarding"] == null;
            if (isOnboarding)
            {
                // Navigate to onboarding page
                rootFrame.Navigate(typeof(WelcomePage), null, new SuppressNavigationTransitionInfo());
            }
            else
            {
                // Navigate to main page
                rootFrame.Navigate(typeof(MainPage), null, new SuppressNavigationTransitionInfo());
            }
        }
    }

    public Frame? EnsureWindowIsInitialized()
    {
        try
    {
        //  NOTE:
        //  Do not repeat app initialization when the Window already has content,
        //  just ensure that the window is active
        if (MainWindow.Content is not Frame rootFrame)
        {
            // Create a Frame to act as the navigation context and navigate to the first page
            rootFrame = new() { CacheSize = 1 };
            rootFrame.NavigationFailed += OnNavigationFailed;

            // Place the frame in the current Window
            MainWindow.Content = rootFrame;
        }

        return rootFrame;
    }

        catch (COMException)
        {
            return null;
        }
    }


#if WINDOWS

    /// <summary>
    /// Gets invoked when the application is activated.
    /// </summary>
    public async Task OnActivatedAsync(AppActivationArguments activatedEventArgs)
    {
        // InitializeApplication accesses UI, needs to be called on UI thread
        await MainWindow.DispatcherQueue.EnqueueAsync(() => InitializeApplicationAsync(activatedEventArgs));
    }

    /// <summary>Handles tel:/sms: links, otherwise parses sefirah://&lt;package&gt; and launches scrcpy for that package.</summary>
    private static async void HandleProtocolActivationArgs(ProtocolActivatedEventArgs protocolArgs)
    {
        // DialRequest v1 (sefirah:dial?...) is checked first so it never falls through to scrcpy mirroring.
        if (DialRequestParser.IsDialRequestUri(protocolArgs.Uri.OriginalString))
        {
            var parsed = DialRequestParser.Parse(protocolArgs.Uri.OriginalString, DateTimeOffset.UtcNow);
            if (parsed.Request is { } request)
                QueueExternalLink(new ExternalLink(false, [request.Number], null) { DialRequest = request }, false);
            else
                QueueExternalLink(null, true);
            return;
        }
        var link = ExternalLinkParser.Parse(protocolArgs.Uri.OriginalString);
        if (link is not null)
        {
            QueueExternalLink(link, false);
            return;
        }

        if (protocolArgs.Uri.Scheme.Equals("tel", StringComparison.OrdinalIgnoreCase))
        {
            QueueExternalLink(null, true);
            return;
        }
        if (protocolArgs.Uri.Scheme.Equals("sms", StringComparison.OrdinalIgnoreCase) || protocolArgs.Uri.Scheme.Equals("smsto", StringComparison.OrdinalIgnoreCase))
        {
            QueueExternalLink(null, true);
            return;
        }
        if (!ExternalLinkParser.IsMirroringUri(protocolArgs.Uri)) return;
        var package = protocolArgs.Uri.Host;
        if (string.IsNullOrEmpty(package)) return;
        var screenMirror = Ioc.Default.GetRequiredService<IScreenMirrorService>();
        screenMirror.LaunchAppByPackage(package);
    }

    public static async Task InitializeApplicationAsync(AppActivationArguments activatedEventArgs)
    {
        try
        {
            switch (activatedEventArgs.Data)
            {
                case ProtocolActivatedEventArgs protocolArgs:
                    if (ExternalLinkParser.Parse(protocolArgs.Uri.OriginalString) is not null || protocolArgs.Uri.Scheme.Equals("tel", StringComparison.OrdinalIgnoreCase) || DialRequestParser.IsDialRequestUri(protocolArgs.Uri.OriginalString))
                        ShowMainWindow();
                    HandleProtocolActivationArgs(protocolArgs);
                    break;
                case ShareTargetActivatedEventArgs shareArgs:
                    MainWindow.AppWindow.Show();
                    MainWindow.Activate();
                    await HandleShareTargetActivation(shareArgs);
                    break;
                default:
                    MainWindow.AppWindow.Show();
                    MainWindow.Activate();
                    break;
            }
        }
        catch (COMException)
        {
            // Data not available 
            // Can happen when share data operation is not completed
            return;
        }
    }

#endif

    private static readonly PendingExternalActivation PendingExternalLink = new();
    private static bool processingExternalLinks;
    private static bool externalDecisionOpen;
    private static int rejectedExternalLinks;
    private static long externalGeneration;
    private static DialRequestReplayGuard? dialRequestReplay;

    /// <summary>A tel:/sms: link clicked inside Sefirah (Sales tab); same path as a link opened from Windows.</summary>
    public static void OpenExternalLink(string rawUri)
    {
        var link = ExternalLinkParser.Parse(rawUri);
        QueueExternalLink(link, link is null);
    }

    private static void QueueExternalLink(ExternalLink? link, bool rejection)
    {
        externalGeneration++;
        if (rejection && MainWindow?.Content is Frame { Content: MainPage })
        {
            // Disarm a waiting call immediately, even while a draft dialog is open.
            Ioc.Default.GetRequiredService<CallsPageViewModel>().ShowInvalidExternalDial(
                new ExternalActivation(Guid.NewGuid().ToString(), null, true));
        }
        var call = Ioc.Default.GetService<ICallFeature>();
        var callActive = call?.PrimaryCall is not null || call?.SecondaryCall is not null;
        if (((externalDecisionOpen || callActive) && link is { IsSms: false }) || !PendingExternalLink.Replace(link, rejection))
            rejectedExternalLinks++;
        TryApplyPendingExternalLink();
    }

    public static async void TryApplyPendingExternalLink()
    {
        if (processingExternalLinks || MainWindow?.Content is not Frame { Content: MainPage mainPage }) return;
        processingExternalLinks = true;
        var failed = false;
        var modalWasShown = false;
        var callDispatched = false;
        try
        {
            ExternalActivation? activation;
            while ((activation = PendingExternalLink.Take()) is not null)
            {
                if (activation.IsRejection)
                {
                    Ioc.Default.GetRequiredService<CallsPageViewModel>().ShowInvalidExternalDial(activation);
                    mainPage.NavigateToPage("Calls");
                    continue;
                }
                var link = activation.Link!;
                if (!link.IsSms)
                {
                    // A queued request must never be delayed by a dialog or a previous call.
                    var call = Ioc.Default.GetService<ICallFeature>();
                    var generalSettings = Ioc.Default.GetRequiredService<IUserSettingsService>().GeneralSettingsService;
                    dialRequestReplay ??= new DialRequestReplayGuard(() => generalSettings.RecentDialRequests, value => generalSettings.RecentDialRequests = value);
                    var now = DateTimeOffset.UtcNow;
                    var decision = ExternalDialDispatch.Decide(activation, now,
                        modalWasShown || callDispatched || call?.PrimaryCall is not null || call?.SecondaryCall is not null,
                        generalSettings.AcceptCrmDialRequests, dialRequestReplay);
                    if (decision.Kind == ExternalDialDispatchKind.Drop)
                    {
                        rejectedExternalLinks++;
                        continue;
                    }
                    if (decision.Kind != ExternalDialDispatchKind.Dispatch)
                    {
                        Ioc.Default.GetRequiredService<CallsPageViewModel>().ShowExternalDialMessage(decision.Kind == ExternalDialDispatchKind.Disabled
                            ? "Volání z CRM (sefirah:dial) je vypnuté. Zapněte ho v Nastavení → General."
                            : "Tento požadavek už byl zpracován; číslo ani kontakt se nemění a hovor se znovu nevytáčí.");
                        mainPage.NavigateToPage("Calls");
                        continue;
                    }
                    callDispatched = true;
                    var dialImmediately = generalSettings.AutoDialTelLinks;
                    // A DialRequest keys the coordinator by its requestId and never waits past its own expiry.
                    Ioc.Default.GetRequiredService<CallsPageViewModel>().PrepareExternalDial(decision.RequestId!, link.Numbers[0], dialImmediately, now - activation.ReceivedAt, link.DialRequest, decision.ExpiresAt);
                    mainPage.NavigateToPage("Calls");
                    continue;
                }
                var vm = Ioc.Default.GetRequiredService<MessagesViewModel>();
                if (ExternalDraftDecision.NeedsDecision(vm.MessageText, vm.StagedAttachments.Count))
                {
                    var generation = externalGeneration;
                    var ticket = new ExternalDraftTicket();
                    var call = Ioc.Default.GetService<ICallFeature>();
                    System.ComponentModel.PropertyChangedEventHandler changed = (_, _) => ticket.Invalidate();
                    System.Collections.Specialized.NotifyCollectionChangedEventHandler collectionChanged = (_, _) => ticket.Invalidate();
                    EventHandler callChanged = (_, _) => ticket.Invalidate();
                    vm.PropertyChanged += changed;
                    vm.StagedAttachments.CollectionChanged += collectionChanged;
                    vm.NewConversationRecipients.CollectionChanged += collectionChanged;
                    if (call is not null) call.ActiveCallChanged += callChanged;
                    var text = vm.MessageText;
                    var attachments = vm.StagedAttachments.ToArray();
                    var recipients = vm.NewConversationRecipients.ToArray();
                    var device = vm.ActiveDevice;
                    var conversation = vm.SelectedConversation;
                    var newConversation = vm.IsNewConversation;
                    var dialog = new ContentDialog
                    {
                        Title = "Replace your message draft?",
                        Content = "Your current message and attachments will be discarded if you replace them.",
                        PrimaryButtonText = "Replace draft",
                        CloseButtonText = "Cancel",
                        DefaultButton = ContentDialogButton.Close,
                        XamlRoot = MainWindow.Content.XamlRoot
                    };
                    modalWasShown = true;
                    externalDecisionOpen = true;
                    ContentDialogResult decision;
                    try { decision = await dialog.ShowAsync(); }
                    finally
                    {
                        externalDecisionOpen = false;
                        vm.PropertyChanged -= changed;
                        vm.StagedAttachments.CollectionChanged -= collectionChanged;
                        vm.NewConversationRecipients.CollectionChanged -= collectionChanged;
                        if (call is not null) call.ActiveCallChanged -= callChanged;
                    }
                    var unchanged = generation == externalGeneration && text == vm.MessageText &&
                        attachments.SequenceEqual(vm.StagedAttachments) && recipients.SequenceEqual(vm.NewConversationRecipients) &&
                        ReferenceEquals(device, vm.ActiveDevice) && ReferenceEquals(conversation, vm.SelectedConversation) &&
                        newConversation == vm.IsNewConversation && !Ioc.Default.GetRequiredService<CallsPageViewModel>().IsDialRequestBusy &&
                        call?.PrimaryCall is null && call?.SecondaryCall is null;
                    if (!unchanged && decision == ContentDialogResult.Primary) rejectedExternalLinks++;
                    if (!unchanged) ticket.Invalidate();
                    if (!ticket.Consume(decision == ContentDialogResult.Primary)) continue;
                }
                ExternalDraftDecision.Apply(true, () => vm.PrepareExternalDraft(link.Numbers, link.Body));
                mainPage.NavigateToPage("Messages");
            }
            if (rejectedExternalLinks > 0)
            {
                var count = rejectedExternalLinks;
                rejectedExternalLinks = 0;
                mainPage.ShowExternalActivationNotice(count);
            }
        }
        catch (Exception ex)
        {
            failed = true;
            Serilog.Log.Warning("Unable to process external request: {ErrorType}", ex.GetType().Name);
            var count = 1 + rejectedExternalLinks + PendingExternalLink.RejectPending();
            rejectedExternalLinks = 0;
            mainPage.ShowExternalActivationNotice(count);
        }
        finally
        {
            externalDecisionOpen = false;
            processingExternalLinks = false;
            if (!failed && (rejectedExternalLinks > 0 || PendingExternalLink.HasPending)) TryApplyPendingExternalLink();
        }
    }

    private void HookEventsForWindow()
    {
#if WINDOWS
        MainWindow.Activated += Window_Activated;
#endif
        MainWindow.Closed += Window_Closed;
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        if (!HandleClosedEvents)
            return;

        if (Ioc.Default.GetService<ISystemTrayService>() is not { IsAvailable: true })
            return;

        args.Handled = true;
        MainWindow.AppWindow.Hide();
    }

    public static void TrayStartScrcpy()
    {
        var device = Ioc.Default.GetRequiredService<IDeviceManager>().ActiveDevice;
        if (device is not null)
            _ = Ioc.Default.GetRequiredService<IScreenMirrorService>().StartScrcpy(device);
    }

    public static void TrayToggleWindow()
    {
        MainWindow.DispatcherQueue.TryEnqueue(() =>
        {
            var presenter = MainWindow.AppWindow.Presenter as OverlappedPresenter;
            var isMinimized = presenter?.State is OverlappedPresenterState.Minimized;

            if (!MainWindow.Visible || isMinimized)
            {
                ShowMainWindow();
                return;
            }

            MainWindow.AppWindow.Hide();
        });
    }

    public static void ShowMainWindow()
    {
        var presenter = MainWindow.AppWindow.Presenter as OverlappedPresenter;
        if (presenter?.State is OverlappedPresenterState.Minimized)
            presenter.Restore();

        MainWindow.AppWindow.Show();
        MainWindow.Activate();
#if WINDOWS
        InteropHelpers.SetForegroundWindow(WindowHandle);
#endif
    }

    public static void TrayExitApplication()
    {
        HandleClosedEvents = false;
        Ioc.Default.GetService<ISystemTrayService>()?.Dispose();
        MainWindow?.Close();
        Current.Exit();
    }

#if WINDOWS
    private void Window_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState is WindowActivationState.CodeActivated ||
            args.WindowActivationState is WindowActivationState.PointerActivated)
            return;

        ApplicationData.Current.LocalSettings.Values["INSTANCE_ACTIVE"] = -Environment.ProcessId;
    }

    public static async Task HandleShareTargetActivation(ShareTargetActivatedEventArgs args)
    {
        var shareOperation = args.ShareOperation;
        var fileTransferService = Ioc.Default.GetRequiredService<IFileTransferService>();
        var items = await shareOperation.Data.GetStorageItemsAsync();
        shareOperation.ReportDataRetrieved();
        shareOperation.ReportCompleted();
        fileTransferService.SendFilesWithPicker(items);
    }
#endif

    private void OnNavigationFailed(object sender, NavigationFailedEventArgs e)
        => new Exception("Failed to load Page " + e.SourcePageType.FullName);

    /// <summary>
    /// Opens DeviceSettingsWindow for the specified device.
    /// </summary>
    public static DeviceSettingsWindow OpenDeviceSettingsWindow(PairedDevice device)
    {
        if (DeviceSettingsWindows.TryGetValue(device.Id, out var existingWindow))
        {
            // Window exists, activate it
            existingWindow.Activate();
            return existingWindow;
        }

        // Create new window
        var newWindow = new DeviceSettingsWindow(device);
        DeviceSettingsWindows[device.Id] = newWindow;
        newWindow.Activate();
        return newWindow;
    }

    /// <summary>
    /// Removes DeviceSettingsWindow when it is closed.
    /// </summary>
    public static void RemoveDeviceSettingsWindow(string deviceId)
    {
        DeviceSettingsWindows.Remove(deviceId);
    }

    /// <summary>
    /// Closes an open DeviceSettingsWindow for the given device, if any.
    /// </summary>
    public static void CloseDeviceSettingsWindow(string deviceId)
    {
        if (!DeviceSettingsWindows.TryGetValue(deviceId, out var window))
            return;

        try
        {
            window.Close();
        }
        catch (Exception)
        {
            DeviceSettingsWindows.Remove(deviceId);
        }
    }
}
