using Sefirah.Services.Integrations.GoogleContacts;

namespace Sefirah.ViewModels.Settings;

// Google Contacts settings (F12). Separate partial file so other settings changes merge cleanly.
public sealed partial class GeneralViewModel
{
    private GooglePeopleContactsService GoogleContacts => Ioc.Default.GetRequiredService<GooglePeopleContactsService>();
    private IGoogleContactsSettings GoogleSettings => Ioc.Default.GetRequiredService<IGoogleContactsSettings>();
    private ISecretStore GoogleSecrets => Ioc.Default.GetRequiredService<ISecretStore>();

    public bool GoogleContactsEnabled
    {
        get => GoogleSettings.GoogleContactsEnabled;
        set
        {
            if (value == GoogleSettings.GoogleContactsEnabled) return;
            GoogleSettings.GoogleContactsEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(GoogleContactsStatus));
            GoogleContacts.NotifyAvailabilityChanged();
        }
    }

    public string GoogleContactsClientId
    {
        get => GoogleSettings.GoogleContactsClientId;
        set
        {
            value = value?.Trim() ?? string.Empty;
            if (value == GoogleSettings.GoogleContactsClientId) return;
            GoogleSettings.GoogleContactsClientId = value;
            // A client secret belongs to one client ID; never reuse it for another client.
            if (GoogleSecrets.IsAvailable) GoogleSecrets.Remove(GoogleOAuthClient.ClientSecretKey);
            OnPropertyChanged();
            OnPropertyChanged(nameof(GoogleContactsStatus));
            GoogleContacts.NotifyAvailabilityChanged();
        }
    }

    [ObservableProperty]
    public partial string GoogleContactsMessage { get; set; } = string.Empty;

    public string GoogleContactsStatus =>
        !GoogleSecrets.IsAvailable ? "Na této platformě chybí bezpečné úložiště přihlášení, funkce není dostupná."
        : GoogleContacts.IsConnected ? (GoogleContactsEnabled ? "Účet připojen. Kontakt se uloží až po vašem potvrzení." : "Účet připojen, ukládání je vypnuté.")
        : string.IsNullOrWhiteSpace(GoogleContactsClientId) ? "Vypnuto: zadejte OAuth Client ID z vlastního Google Cloud projektu."
        : "Účet není připojen.";

    /// <param name="clientSecret">Current PasswordBox content; stored only now (explicit action), never per keystroke. Empty keeps the stored one.</param>
    [RelayCommand]
    private async Task ConnectGoogleAsync(string? clientSecret)
    {
        GoogleContactsMessage = "Dokončete přihlášení v prohlížeči…";
        var result = await GoogleContacts.Auth.ConnectAsync(CancellationToken.None, clientSecret);
        GoogleContactsMessage = result.Status switch
        {
            ConnectStatus.Connected => "Připojeno.",
            ConnectStatus.NotConfigured => "Chybí Client ID nebo bezpečné úložiště.",
            ConnectStatus.Cancelled => "Přihlášení zrušeno.",
            _ => $"Přihlášení se nezdařilo ({result.Code}).",
        };
        OnPropertyChanged(nameof(GoogleContactsStatus));
        GoogleContacts.NotifyAvailabilityChanged();
    }

    [RelayCommand]
    private async Task DisconnectGoogleAsync()
    {
        await GoogleContacts.Auth.DisconnectAsync(CancellationToken.None);
        GoogleContactsMessage = "Odpojeno, uložené přihlášení bylo smazáno a Google požádán o jeho zneplatnění.";
        OnPropertyChanged(nameof(GoogleContactsStatus));
        GoogleContacts.NotifyAvailabilityChanged();
    }
}
