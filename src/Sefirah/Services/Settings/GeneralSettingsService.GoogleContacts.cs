using Sefirah.Services.Integrations.GoogleContacts;

namespace Sefirah.Services.Settings;

// Separate partial file to keep merges with other settings changes simple.
internal sealed partial class GeneralSettingsService : IGoogleContactsSettings
{
    /// <summary>Off by default; nothing is sent to Google until the user enables it and signs in.</summary>
    public bool GoogleContactsEnabled
    {
        get => Get(false);
        set => Set(value);
    }

    /// <summary>OAuth client ID of the user's own Google Cloud "Desktop app" client. Not a secret.</summary>
    public string GoogleContactsClientId
    {
        get => Get(string.Empty) ?? string.Empty;
        set => Set(value);
    }
}
