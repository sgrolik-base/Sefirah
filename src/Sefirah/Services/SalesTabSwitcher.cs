using Sefirah.Data.Models;
using Sefirah.Utils;
using Sefirah.Views;

namespace Sefirah.Services;

/// <summary>
/// Switches the main window to the Sales tab once per call when it starts ringing or dialing (mod 0017).
/// Listens to the Bluetooth line next to CallFeature and gets phone-app call info from MessageHandler.
/// </summary>
public sealed class SalesTabSwitcher
{
    private readonly SalesAutoSwitchGate gate = new();
    private readonly IGeneralSettingsService settings;
    private readonly ILogger logger;

    public SalesTabSwitcher(IPhoneLineService phoneLineService, IGeneralSettingsService settings, ILogger logger)
    {
        this.settings = settings;
        this.logger = logger;
        phoneLineService.CallStateChanged += OnCallStateChanged;
    }

    private void OnCallStateChanged(object? sender, IPhoneCall call)
    {
        try
        {
            if (gate.ShouldSwitch(settings.SwitchToSalesOnCalls, call.CallId, call.Status))
                SwitchToSales();
        }
        catch (Exception ex)
        {
            logger.Debug("Failed to switch to the Sales tab.", ex);
        }
    }

    /// <summary>Phone-app call info (no Bluetooth line); ignored when the Bluetooth line handles calls.</summary>
    public void OnPhoneAppCallInfo(PairedDevice device, CallInfo callInfo)
    {
        if (!string.IsNullOrEmpty(device.CallsTransportDeviceId))
            return;

        var key = $"app_{device.Id}_{callInfo.PhoneNumber}";
        if (callInfo.CallState is not CallState.Ringing)
        {
            gate.Forget(key);
            return;
        }

        if (gate.ShouldSwitch(settings.SwitchToSalesOnCalls, key, CallingPhoneCallStatus.Incoming))
            SwitchToSales();
    }

    private static void SwitchToSales() =>
        App.MainWindow?.DispatcherQueue.TryEnqueue(() =>
        {
            if (App.MainWindow?.Content is Frame { Content: MainPage mainPage })
                mainPage.NavigateToPage("Sales");
        });
}
