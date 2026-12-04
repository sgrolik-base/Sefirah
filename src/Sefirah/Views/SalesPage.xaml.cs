using Sefirah.Utils;
using Windows.System;
#if WINDOWS
using Microsoft.Web.WebView2.Core;
#endif

namespace Sefirah.Views;

/// <summary>
/// Sales tab: the local Call Cockpit page in a WebView2 (mod 0017). The page is cached
/// (NavigationCacheMode.Required), so the cockpit keeps running across tab switches.
/// </summary>
public sealed partial class SalesPage : Page
{
    private readonly IGeneralSettingsService settings = Ioc.Default.GetRequiredService<IUserSettingsService>().GeneralSettingsService;
    private Uri? pageUri;
#if WINDOWS
    private WebView2? webView;
    private readonly HashSet<ulong> cancelledNavigations = [];
#endif

    public SalesPage()
    {
        InitializeComponent();
        StartScriptPath.Text = SalesCockpit.StartScript;
        Loaded += SalesPage_Loaded;
#if WINDOWS
        // Cockpit follows Sefirah's light/dark theme: reload it in the new look.
        ActualThemeChanged += (_, _) =>
        {
            if (pageUri is not null && UnavailablePanel.Visibility == Visibility.Collapsed)
                Load(pageUri);
        };
#endif
    }

    private void SalesPage_Loaded(object sender, RoutedEventArgs e)
    {
        var uri = SalesCockpit.PageUri(settings.CallCockpitUrl);
        // Coming back to the cached tab: keep the running page unless the URL changed or it failed.
        if (uri is not null && uri == pageUri && UnavailablePanel.Visibility == Visibility.Collapsed)
            return;
        Load(uri);
    }

    private void Load(Uri? uri)
    {
        pageUri = uri;
        if (uri is null)
        {
            ShowUnavailable("Neplatná adresa Call Cockpitu",
                "Nastavení → General → Call Cockpit URL musí být adresa http://127.0.0.1 nebo http://localhost.");
            return;
        }

#if WINDOWS
        UnavailablePanel.Visibility = Visibility.Collapsed;
        if (webView is null)
        {
            // Transparent so Sefirah's Mica shows through, like the other tabs.
            webView = new WebView2 { DefaultBackgroundColor = Microsoft.UI.Colors.Transparent };
            webView.CoreWebView2Initialized += WebView_CoreWebView2Initialized;
            webView.NavigationStarting += WebView_NavigationStarting;
            webView.NavigationCompleted += WebView_NavigationCompleted;
            WebViewHost.Children.Add(webView);
        }

        webView.Visibility = Visibility.Visible;
        var target = EmbedTarget(uri);
        if (webView.CoreWebView2 is not null)
            webView.CoreWebView2.Navigate(target.AbsoluteUri);
        else
            webView.Source = target;
#else
        ShowUnavailable("Call Cockpit se otevře v prohlížeči",
            "Vložený prohlížeč (WebView2) není v této verzi Sefirah k dispozici.", showBrowser: true);
#endif
    }

    private void ShowUnavailable(string title, string detail, bool showBrowser = false)
    {
#if WINDOWS
        if (webView is not null)
            webView.Visibility = Visibility.Collapsed;
#endif
        UnavailableTitle.Text = title;
        UnavailableDetail.Text = detail;
        OpenInBrowserButton.Visibility = showBrowser && pageUri is not null ? Visibility.Visible : Visibility.Collapsed;
        UnavailablePanel.Visibility = Visibility.Visible;
    }

    private void Retry_Click(object sender, RoutedEventArgs e) => Load(SalesCockpit.PageUri(settings.CallCockpitUrl));

    private async void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = Path.GetDirectoryName(SalesCockpit.StartScript)!;
#if WINDOWS
            await Launcher.LaunchFolderPathAsync(folder);
#else
            await Launcher.LaunchUriAsync(new Uri(folder));
#endif
        }
        catch (Exception)
        {
            // The path stays visible and selectable in the panel.
        }
    }

    private async void OpenInBrowser_Click(object sender, RoutedEventArgs e)
    {
        if (pageUri is not null)
            await Launcher.LaunchUriAsync(pageUri);
    }

    /// <summary>tel:/sms: go to Sefirah's dialer / SMS draft, other web pages to the default browser.</summary>
    private void Route(CockpitLinkAction action, string target)
    {
        switch (action)
        {
            case CockpitLinkAction.Telephony:
                DispatcherQueue.TryEnqueue(() => App.OpenExternalLink(target));
                break;
            case CockpitLinkAction.Browser when Uri.TryCreate(target, UriKind.Absolute, out var uri):
                DispatcherQueue.TryEnqueue(async () =>
                {
                    try { await Launcher.LaunchUriAsync(uri); }
                    catch (Exception) { }
                });
                break;
        }
    }

#if WINDOWS
    /// <summary>Cockpit URL with Sefirah's theme and the accent shade WinUI uses for it (AccentLight2 dark / AccentDark1 light).</summary>
    private Uri EmbedTarget(Uri page)
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var accent = new Windows.UI.ViewManagement.UISettings().GetColorValue(
            dark ? Windows.UI.ViewManagement.UIColorType.AccentLight2 : Windows.UI.ViewManagement.UIColorType.AccentDark1);
        return SalesCockpit.EmbedUri(page, dark, accent.R, accent.G, accent.B);
    }

    private void WebView_CoreWebView2Initialized(WebView2 sender, CoreWebView2InitializedEventArgs args)
    {
        if (args.Exception is not null)
        {
            ShowUnavailable("WebView2 se nespustil", args.Exception.Message);
            // A WebView2 that failed to start cannot be reused: Retry builds a new one.
            WebViewHost.Children.Remove(sender);
            webView = null;
            try { sender.Close(); } catch (Exception) { }
            return;
        }

        sender.CoreWebView2.NewWindowRequested += CoreWebView2_NewWindowRequested;
        sender.CoreWebView2.LaunchingExternalUriScheme += CoreWebView2_LaunchingExternalUriScheme;
        sender.CoreWebView2.FrameNavigationStarting += CoreWebView2_FrameNavigationStarting;
#if !DEBUG
        sender.CoreWebView2.Settings.AreDevToolsEnabled = false;
        sender.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
#endif
    }

    private void WebView_NavigationStarting(WebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        var action = pageUri is null ? CockpitLinkAction.Block : SalesCockpit.Classify(args.Uri, pageUri);
        if (action is CockpitLinkAction.Allow)
            return;

        args.Cancel = true;
        cancelledNavigations.Add(args.NavigationId);
        // Only a click may dial or open the browser; script-started navigations are just cancelled.
        if (args.IsUserInitiated)
            Route(action, args.Uri);
    }

    private void CoreWebView2_FrameNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        // Frames may only show cockpit pages; nothing is routed out of a frame.
        if (pageUri is null || SalesCockpit.Classify(args.Uri, pageUri) is not CockpitLinkAction.Allow)
            args.Cancel = true;
    }

    private void CoreWebView2_NewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        // Never open a second WebView window.
        args.Handled = true;
        if (pageUri is not null && args.IsUserInitiated)
            Route(SalesCockpit.Classify(args.Uri, pageUri, newWindow: true), args.Uri);
    }

    private void CoreWebView2_LaunchingExternalUriScheme(CoreWebView2 sender, CoreWebView2LaunchingExternalUriSchemeEventArgs args)
    {
        // Backup for schemes that skip NavigationStarting; no external app is launched from the WebView.
        args.Cancel = true;
        if (pageUri is not null && args.IsUserInitiated)
            Route(SalesCockpit.Classify(args.Uri, pageUri), args.Uri);
    }

    private void WebView_NavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        // Links routed out of the WebView end as cancelled navigations; only a failed cockpit load shows the panel.
        if (cancelledNavigations.Remove(args.NavigationId) || args.IsSuccess
            || args.WebErrorStatus is CoreWebView2WebErrorStatus.OperationCanceled)
            return;

        ShowUnavailable("Call Cockpit neběží",
            $"Stránku {pageUri?.AbsoluteUri} se nepodařilo načíst ({args.WebErrorStatus}).");
    }
#endif
}
