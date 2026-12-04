using Sefirah.Services.Integrations.Compass;
using Sefirah.Services.Integrations.GoogleContacts;

namespace Sefirah.ViewModels.Settings;

// Compass write-back settings. Separate partial file so other settings changes merge cleanly.
public sealed partial class GeneralViewModel
{
    private ICompassSettings CompassSettings => Ioc.Default.GetRequiredService<ICompassSettings>();
    private CompassOAuthClient CompassAuth => Ioc.Default.GetRequiredService<CompassOAuthClient>();
    private CompassCallSink CompassSink => Ioc.Default.GetRequiredService<CompassCallSink>();

    public bool CompassWriteBackEnabled
    {
        get => CompassSettings.CompassWriteBackEnabled;
        set
        {
            if (value == CompassSettings.CompassWriteBackEnabled) return;
            CompassSettings.CompassWriteBackEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CompassStatus));
            ConnectCompassCommand.NotifyCanExecuteChanged();
        }
    }

    [ObservableProperty]
    public partial string CompassMessage { get; set; } = string.Empty;

    public string CompassStatus =>
        !CompassAuth.IsAvailable ? "Na této platformě chybí bezpečné úložiště přihlášení, funkce není dostupná."
        : CompassSink.State switch
        {
            CompassConnectionState.Disabled => CompassAuth.IsConnected ? "Účet připojen, zápis je vypnutý." : "Vypnuto. Po hovoru zůstává Kopírovat pro Compass.",
            CompassConnectionState.NotConnected => "Zapnuto, ale účet není připojen. Klikněte na Připojit.",
            CompassConnectionState.NeedsReconnect => "Compass odmítl přihlášení. Připojte účet znovu; neodeslané zápisy čekají.",
            _ => "Připojeno. Zápis hovoru do Compassu proběhne až po vašem potvrzení návrhu.",
        };

    // Připojit registers a client at Compass and opens the browser sign-in, so it is offered only while write-back is on.
    private bool CanConnectCompass() => CompassSettings.CompassWriteBackEnabled;

    [RelayCommand(CanExecute = nameof(CanConnectCompass))]
    private async Task ConnectCompassAsync()
    {
        CompassMessage = "Dokončete přihlášení v prohlížeči…";
        var result = await CompassAuth.ConnectAsync(CancellationToken.None);
        if (result.Status == ConnectStatus.Connected)
            CompassSink.ResetConnectionState();
        CompassMessage = result.Status switch
        {
            ConnectStatus.Connected => "Připojeno.",
            ConnectStatus.NotConfigured => "Chybí bezpečné úložiště přihlášení.",
            ConnectStatus.Cancelled => "Přihlášení zrušeno.",
            // Compass's help says only Claude apps may connect; a refusal here is the expected form of that (see docs).
            _ => $"Přihlášení se nezdařilo ({result.Code}). Compass možná nepovoluje jiné aplikace než Claude; použijte Kopírovat pro Compass.",
        };
        OnPropertyChanged(nameof(CompassStatus));
    }

    [RelayCommand]
    private async Task DisconnectCompassAsync()
    {
        await CompassAuth.DisconnectAsync(CancellationToken.None);
        CompassMessage = "Odpojeno, uložené přihlášení bylo smazáno a Compass požádán o jeho zneplatnění.";
        OnPropertyChanged(nameof(CompassStatus));
    }
}
